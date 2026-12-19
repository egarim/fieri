using System.Reflection;
using System.Text.RegularExpressions;
using Fieri.Cli;
using Xunit;

namespace Fieri.Tests;

// T-FIE-41: README, AUDIT and ROADMAP describe what exists now: an opt-in, unreviewed bwrap worker
// sandbox and an opt-in, unreviewed C# skill runner. These tests keep the README's links honest and
// keep the stale "not provided today" claims from coming back.
// T-FIE-57: `fieri key new` exists, so the README no longer says key generation is not provided, and
// README, AUDIT and ROADMAP name the bench --direct overhead measurement as a current known gap.
// T-FIE-69: the README worker-call usage is the CLI's own line, and README, AUDIT and ROADMAP M4 name the
// seatbelt (T-FIE-59) and jobobject (T-FIE-42) worker modes as opt-in, unreviewed and under R-SEC1.
// T-FIE-73: the README names the appcontainer mode (T-FIE-72) as opt-in, unreviewed and under R-SEC1, and
// links docs/WINDOWS-WORKER-SANDBOX.md.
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
    public void ReadmeHasNoStaleKeyGenerationClaim()
    {
        var readme = Read("README.md");
        Assert.DoesNotContain("Key generation and distribution are not provided", readme, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Key generation is not provided", readme, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fieri key new", readme, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadmeAuditAndRoadmapStateBenchDirectGap()
    {
        foreach (var relative in new[] { "README.md", Path.Combine("docs", "AUDIT.md"), Path.Combine("docs", "ROADMAP.md") })
        {
            var text = Read(relative);
            Assert.Contains("bench --direct", text, StringComparison.Ordinal);
            Assert.True(Regex.IsMatch(text, @"`bench --direct` overhead measurement[^\n]*known gap|known gap[^\n]*`bench --direct` overhead measurement"),
                $"{relative} does not state the bench --direct overhead measurement as a known gap");
        }
        // In the README the gap sits in the "What is still missing" list.
        var readme = Read("README.md");
        var missing = readme.IndexOf("What is still missing:", StringComparison.Ordinal);
        Assert.True(missing >= 0, "README.md has no 'What is still missing:' list");
        var gap = readme.IndexOf("`bench --direct` overhead measurement", missing, StringComparison.Ordinal);
        var nextHeading = readme.IndexOf("\n## ", missing, StringComparison.Ordinal);
        Assert.True(gap > missing && (nextHeading < 0 || gap < nextHeading), "README.md does not list the bench --direct gap under 'What is still missing:'");
    }

    // T-FIE-61: the README describes the paired direct bench (overhead.paired, noiseMs and the four verdicts) and
    // no longer offers the T-FIE-57 single unpaired sample, or overheadMs alone, as the overhead.
    [Fact]
    public void ReadmeDescribesPairedDirectBench()
    {
        var readme = Read("README.md");
        Assert.Contains("--direct", readme, StringComparison.Ordinal);
        Assert.Contains("overhead.paired", readme, StringComparison.Ordinal);
        Assert.Contains("noiseMs", readme, StringComparison.Ordinal);
        foreach (var verdict in new[] { "too-few-samples", "within-noise", "overhead", "faster" })
            Assert.Contains($"`{verdict}`", readme, StringComparison.Ordinal);
        Assert.Contains("alternating", readme, StringComparison.OrdinalIgnoreCase);
        // The T-FIE-57 sentence that called the self-check median minus the unpaired direct median the overhead.
        Assert.DoesNotContain("and the self-check median minus the direct median.", readme, StringComparison.Ordinal);
        // The single unpaired T-FIE-57 sample (1239.421 ms, ratio 1.034) is not quoted as an overhead figure.
        Assert.DoesNotContain("1239.421", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("1.034", readme, StringComparison.Ordinal);
        // Where the README names overheadMs, it says that it is not the paired figure.
        foreach (Match match in Regex.Matches(readme, @"[^\n]*`overheadMs`[^\n]*"))
            Assert.Contains("not paired", match.Value, StringComparison.Ordinal);
    }

    // T-FIE-62: README, AUDIT and ROADMAP name `fieri bench-summary` as read-only, and the README lists the overall
    // verdicts it prints. The bench --direct gap stays stated (ReadmeAuditAndRoadmapStateBenchDirectGap).
    [Fact]
    public void ReadmeDescribesBenchSummary()
    {
        var readme = Read("README.md");
        Assert.Contains("fieri bench-summary", readme, StringComparison.Ordinal);
        Assert.Contains("read-only", readme, StringComparison.Ordinal);
        foreach (var word in new[] { "`mixed`", "`single-machine`", "`within-noise`", "`overhead`", "`faster`" })
            Assert.Contains(word, readme, StringComparison.Ordinal);
        foreach (var relative in new[] { Path.Combine("docs", "AUDIT.md"), Path.Combine("docs", "ROADMAP.md"), Path.Combine("docs", "PERFORMANCE.md") })
            Assert.Contains("bench-summary", Read(relative), StringComparison.Ordinal);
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

    // The CLI's worker-call usage line. It is internal to Fieri.Cli, so it is read by reflection; it is a
    // const, and its raw value is exactly the text the CLI prints.
    static string CliWorkerCallUsage()
    {
        var field = typeof(Program).GetField("WorkerCallUsage", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(field);
        var value = field!.GetRawConstantValue() as string;
        Assert.False(string.IsNullOrEmpty(value));
        return value!;
    }

    // T-FIE-69 AC1: every worker-call usage line in the README (a code span starting "fieri worker-call [")
    // equals Program.WorkerCallUsage, so it lists the seatbelt mode.
    [Fact]
    public void ReadmeWorkerCallUsageMatchesCli()
    {
        var usage = CliWorkerCallUsage();
        Assert.Contains("seatbelt", usage, StringComparison.Ordinal);
        var spans = Regex.Matches(Read("README.md"), @"`(fieri worker-call \[[^`\n]*)`")
            .Select(m => m.Groups[1].Value)
            .ToList();
        Assert.NotEmpty(spans);
        foreach (var span in spans)
            Assert.Equal(usage, span);
        Assert.Contains(spans, s => s.Contains("seatbelt", StringComparison.Ordinal));
    }

    static string RoadmapM4()
    {
        var roadmap = Read(Path.Combine("docs", "ROADMAP.md"));
        var start = roadmap.IndexOf("\n- M4:", StringComparison.Ordinal);
        Assert.True(start >= 0, "docs/ROADMAP.md has no M4 entry");
        var end = roadmap.IndexOf("\n- M5:", start, StringComparison.Ordinal);
        return end < 0 ? roadmap[start..] : roadmap[start..end];
    }

    // T-FIE-69 AC2 and AC3: README, AUDIT and ROADMAP M4 each have a line that names the seatbelt mode with
    // T-FIE-59, and one that names the jobobject mode with T-FIE-42, each saying opt-in, unreviewed and
    // R-SEC1. The stale "Independent reviewer authentication" gap is gone from README and AUDIT.
    [Fact]
    public void EveryIsolationModeSaysUnreviewed()
    {
        var documents = new (string Name, string Text)[]
        {
            ("README.md", Read("README.md")),
            ("docs/AUDIT.md", Read(Path.Combine("docs", "AUDIT.md"))),
            ("docs/ROADMAP.md M4", RoadmapM4()),
        };
        foreach (var (name, text) in documents)
        {
            foreach (var (mode, task) in new[] { ("seatbelt", "T-FIE-59"), ("jobobject", "T-FIE-42") })
            {
                var lines = text.Split('\n');
                var found = lines.Any(line =>
                    line.Contains($"WorkerIsolation={mode}", StringComparison.Ordinal) &&
                    line.Contains(task, StringComparison.Ordinal) &&
                    line.Contains("opt-in", StringComparison.OrdinalIgnoreCase) &&
                    line.Contains("unreviewed", StringComparison.OrdinalIgnoreCase) &&
                    line.Contains("R-SEC1", StringComparison.Ordinal));
                Assert.True(found, $"{name} has no line naming `WorkerIsolation={mode}` ({task}) as opt-in, unreviewed and under R-SEC1");
            }
        }

        foreach (var relative in new[] { "README.md", Path.Combine("docs", "AUDIT.md") })
            Assert.DoesNotContain("Independent reviewer authentication", Read(relative), StringComparison.OrdinalIgnoreCase);
    }

    // T-FIE-73: one README line names `WorkerIsolation=appcontainer` as opt-in, unreviewed and under R-SEC1 and
    // links docs/WINDOWS-WORKER-SANDBOX.md, which exists and says the same; the README never calls the mode
    // reviewed or verified.
    [Fact]
    public void ReadmeClaimsAppContainerIsOptInAndUnreviewed()
    {
        const string doc = "docs/WINDOWS-WORKER-SANDBOX.md";
        static bool IsDoc(string target) => target.Replace('\\', '/').TrimStart('.', '/').Equals(doc, StringComparison.Ordinal);

        var readme = Read("README.md");
        var line = readme.Split('\n').FirstOrDefault(l =>
            l.Contains("WorkerIsolation=appcontainer", StringComparison.Ordinal) &&
            l.Contains("opt-in", StringComparison.OrdinalIgnoreCase) &&
            l.Contains("unreviewed", StringComparison.OrdinalIgnoreCase) &&
            l.Contains("R-SEC1", StringComparison.Ordinal) &&
            RelativeLinkTargets(l).Any(IsDoc));
        Assert.True(line is not null,
            $"README.md has no line naming `WorkerIsolation=appcontainer` as opt-in, unreviewed and under R-SEC1 with a link to {doc}");
        Assert.Contains(RelativeLinkTargets(readme), IsDoc);

        var path = Path.Combine(RepoRoot(), "docs", "WINDOWS-WORKER-SANDBOX.md");
        Assert.True(File.Exists(path), $"{doc} does not exist");
        var text = File.ReadAllText(path);
        foreach (var word in new[] { "WorkerIsolation=appcontainer", "opt-in", "unreviewed", "R-SEC1" })
            Assert.Contains(word, text, StringComparison.Ordinal);

        foreach (var claim in new[] { "AppContainer mode is reviewed", "AppContainer mode is verified", "AppContainer mode has been reviewed", "AppContainer mode has been verified" })
            Assert.DoesNotContain(claim, readme, StringComparison.OrdinalIgnoreCase);
    }
}
