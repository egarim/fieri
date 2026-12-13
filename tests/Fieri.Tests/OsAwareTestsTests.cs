using System.Reflection;
using Xunit;

// T-FIE-64: the OS-aware fact attributes (PlatformFacts.cs) skip exactly where they should, and the eight
// sandbox/worker test classes put every test behind exactly one of them. Tests in those files that assert on
// every OS live in sibling *AnyOsTests classes, which keep running everywhere.
public sealed class OsAwareTestsTests
{
    static readonly Type[] PlatformAttributes =
        [typeof(LinuxFactAttribute), typeof(UnixFactAttribute), typeof(WindowsFactAttribute), typeof(MacFactAttribute)];

    static readonly string[] EightClasses =
    [
        "BwrapEscapeTests", "BwrapWorkerIsolationTests", "JobObjectWorkerLimitsTests", "SeatbeltEscapeTests",
        "ScriptSkillEscapeTests", "ScriptSkillExecutionTests", "WorkerProcessLimitTests", "WorkerProcessTimeoutTests",
    ];

    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    /// <summary>On the matching host Skip is null; on any other host Skip names the required OS.</summary>
    static void AssertSkip(string? skip, bool hostMatches, string osName)
    {
        if (hostMatches) Assert.Null(skip);
        else
        {
            Assert.NotNull(skip);
            Assert.Contains(osName, skip);
            Assert.Contains("not applicable", skip);
        }
    }

    [Fact]
    public void LinuxFact_skips_unless_linux()
    {
        AssertSkip(new LinuxFactAttribute().Skip, OperatingSystem.IsLinux(), "Linux");
        // Both branches, whatever the host: the seam stands for the host check.
        AssertSkip(new LinuxFactAttribute(hostIsLinux: true).Skip, true, "Linux");
        AssertSkip(new LinuxFactAttribute(hostIsLinux: false).Skip, false, "Linux");
    }

    [Fact]
    public void UnixFact_skips_unless_unix()
    {
        var unix = OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD();
        Assert.Equal(unix, UnixFactAttribute.HostIsUnix);
        if (OperatingSystem.IsWindows()) Assert.False(unix);
        AssertSkip(new UnixFactAttribute().Skip, unix, "Unix");
        AssertSkip(new UnixFactAttribute(hostIsUnix: true).Skip, true, "Unix");
        AssertSkip(new UnixFactAttribute(hostIsUnix: false).Skip, false, "Unix");
    }

    [Fact]
    public void WindowsFact_skips_unless_windows()
    {
        AssertSkip(new WindowsFactAttribute().Skip, OperatingSystem.IsWindows(), "Windows");
        AssertSkip(new WindowsFactAttribute(hostIsWindows: true).Skip, true, "Windows");
        AssertSkip(new WindowsFactAttribute(hostIsWindows: false).Skip, false, "Windows");
    }

    [Fact]
    public void MacFact_skips_unless_macos()
    {
        AssertSkip(new MacFactAttribute().Skip, OperatingSystem.IsMacOS(), "macOS");
        AssertSkip(new MacFactAttribute(hostIsMacOS: true).Skip, true, "macOS");
        AssertSkip(new MacFactAttribute(hostIsMacOS: false).Skip, false, "macOS");
    }

    // The specialised attributes stay platform attributes: they skip at least where [LinuxFact] does.
    [Fact]
    public void Specialised_linux_attributes_are_linux_facts()
    {
        Assert.True(typeof(LinuxFactAttribute).IsAssignableFrom(typeof(LinuxBwrapFactAttribute)));
        if (!OperatingSystem.IsLinux())
            Assert.Contains("Linux", new LinuxBwrapFactAttribute().Skip);
        var sandboxFact = typeof(BwrapWorkerIsolationTests).GetNestedType("BwrapSandboxFactAttribute", BindingFlags.NonPublic);
        Assert.NotNull(sandboxFact);
        Assert.True(typeof(LinuxFactAttribute).IsAssignableFrom(sandboxFact));
    }

    [Fact]
    public void Eight_worker_sandbox_classes_use_platform_attributes()
    {
        var types = typeof(OsAwareTestsTests).Assembly.GetTypes();
        foreach (var name in EightClasses)
        {
            var type = Assert.Single(types, t => t.Name == name && !t.IsNested);
            var tests = type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Where(m => m.GetCustomAttributes<FactAttribute>(inherit: true).Any())
                .ToList();
            Assert.True(tests.Count > 0, $"{name} has no test methods.");

            foreach (var method in tests)
            {
                var facts = method.GetCustomAttributes<FactAttribute>(inherit: true).ToList();
                var platform = facts.Where(f => PlatformAttributes.Any(p => p.IsInstanceOfType(f))).ToList();
                Assert.True(platform.Count == 1,
                    $"{name}.{method.Name} carries {platform.Count} of LinuxFact, UnixFact, WindowsFact, MacFact; exactly one is required.");
                Assert.True(facts.Count == 1, $"{name}.{method.Name} carries another test attribute besides its platform attribute.");
                Assert.Single(PlatformAttributes, p => p.IsInstanceOfType(platform[0]));
            }
        }
    }

    // The reviewer-facing docs name each of the eight files with its attribute, and the matrix records
    // platform-specific tests as skipped, not applicable, off their OS.
    [Fact]
    public void Os_test_docs_map_the_eight_files()
    {
        var handover = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "HANDOVER-OS-TESTS-1.md"));
        foreach (var name in EightClasses)
            Assert.Contains($"`{name}.cs`", handover, StringComparison.Ordinal);
        foreach (var attribute in new[] { "[LinuxFact]", "[UnixFact]", "[WindowsFact]", "[MacFact]" })
            Assert.Contains(attribute, handover, StringComparison.Ordinal);
        foreach (var reason in new[] { LinuxFactAttribute.NotLinuxReason, UnixFactAttribute.NotUnixReason, WindowsFactAttribute.NotWindowsReason, MacFactAttribute.NotMacReason })
            Assert.Contains(reason, handover, StringComparison.Ordinal);

        var matrix = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "VERIFICATION-MATRIX.md"));
        Assert.Contains("T-FIE-64", matrix, StringComparison.Ordinal);
        Assert.Contains("skipped-not-applicable", matrix, StringComparison.Ordinal);
        foreach (var name in EightClasses)
            Assert.Contains(name, matrix, StringComparison.Ordinal);
    }
}
