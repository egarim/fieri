using System.Reflection;
using Xunit;

// T-FIE-65: in a namespace so the full name is Fieri.Tests.OsAwareTestsTests.<test> and the check
// `dotnet test Fieri.slnx -c Release --filter .OsAwareTestsTests.` matches these tests (without it, it matched none).
namespace Fieri.Tests;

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

    // T-FIE-65: the seven files whose fixtures now live under PlatformFacts.ResolvedTempRoot.
    static readonly string[] SevenClasses =
    [
        "CodeApplyTests", "KeyCommandTests", "SignCommandTests", "SignedEvidenceTests",
        "SkillStoreTests", "SymlinkRefusalTests", "VerifyKnownKeysTests",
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

    // T-FIE-65 AC1: ResolvedTempRoot is the temp directory as the spec's expression resolves it. That expression
    // only follows a link at the temp directory itself, so it is the realpath exactly when no ancestor of the
    // temp directory is a link (Linux /tmp/). On macOS /var is a link and the expression stays /var/folders/...,
    // so there ResolvedTempRoot is checked as a realpath instead (below and in ResolvedTempRoot_on_macos...).
    [Fact]
    public void ResolvedTempRoot_is_the_realpath_of_the_temp_directory()
    {
        var temp = Path.GetTempPath();
        var expected = new DirectoryInfo(Path.GetTempPath()).ResolveLinkTarget(true)?.FullName ?? Path.GetFullPath(Path.GetTempPath());
        if (!PlatformFacts.HasLinkedComponent(temp))
            Assert.True(PlatformFacts.ResolvedTempRoot == expected, $"ResolvedTempRoot '{PlatformFacts.ResolvedTempRoot}' != '{expected}'.");

        // On every OS: an existing directory, no linked component, a trailing separator like GetTempPath,
        // and the same directory as GetTempPath.
        var root = PlatformFacts.ResolvedTempRoot;
        Assert.True(Path.EndsInDirectorySeparator(root));
        Assert.True(Directory.Exists(root));
        Assert.False(PlatformFacts.HasLinkedComponent(root));
        var name = "fieri-t-fie-65-" + Guid.NewGuid().ToString("N");
        var marker = Directory.CreateDirectory(Path.Combine(temp, name));
        try { Assert.True(Directory.Exists(Path.Combine(root, name))); }
        finally { marker.Delete(); }
    }

    // T-FIE-65 AC3: on macOS the default temp root /var/folders/... resolves to /private/var/folders/....
    [Fact]
    public void ResolvedTempRoot_on_macos_starts_with_private_var_folders()
    {
        if (OperatingSystem.IsMacOS() && Path.GetTempPath().StartsWith("/var/folders/", StringComparison.Ordinal))
            Assert.StartsWith("/private/var/folders/", PlatformFacts.ResolvedTempRoot, StringComparison.Ordinal);
        else
            Assert.Equal(PlatformFacts.RealPath(Path.GetTempPath()), Path.TrimEndingDirectorySeparator(PlatformFacts.ResolvedTempRoot));
    }

    // RealPath resolves a link in an ancestor, not only at the last component (the macOS /var case),
    // and CreateTempSubdirectory makes a fresh directory under the resolved root.
    [UnixFact]
    public void RealPath_resolves_linked_ancestors()
    {
        var real = PlatformFacts.CreateTempSubdirectory("fieri-t-fie-65-real-");
        var link = Path.Combine(PlatformFacts.ResolvedTempRoot, "fieri-t-fie-65-link-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.StartsWith(PlatformFacts.ResolvedTempRoot, real.FullName, StringComparison.Ordinal);
            Assert.Empty(real.GetFileSystemInfos());
            var inner = real.CreateSubdirectory("T");
            Directory.CreateSymbolicLink(link, real.FullName);
            var through = Path.Combine(link, "T");
            Assert.True(PlatformFacts.HasLinkedComponent(through));
            Assert.Null(new DirectoryInfo(through).ResolveLinkTarget(true)); // why the spec's expression misses /var
            Assert.Equal(inner.FullName, PlatformFacts.RealPath(through));
            Assert.Equal(Path.Combine(inner.FullName, "missing"), PlatformFacts.RealPath(Path.Combine(through, "missing")));
        }
        finally
        {
            File.Delete(link);
            real.Delete(recursive: true);
        }
    }

    // T-FIE-65 AC2/AC3: the seven files create their fixtures under ResolvedTempRoot, never under the raw
    // GetTempPath() root, and each has a test that branches on OperatingSystem.IsMacOS() for the temp root.
    [Fact]
    public void Seven_files_use_resolved_temp_root()
    {
        var types = typeof(OsAwareTestsTests).Assembly.GetTypes();
        foreach (var name in SevenClasses)
        {
            var source = File.ReadAllText(Path.Combine(RepoRoot(), "tests", "Fieri.Tests", name + ".cs"));
            Assert.DoesNotContain("Directory.CreateTempSubdirectory(", source, StringComparison.Ordinal);
            Assert.DoesNotContain("Path.Combine(Path.GetTempPath()", source, StringComparison.Ordinal);
            Assert.Contains("PlatformFacts.CreateTempSubdirectory(", source, StringComparison.Ordinal);
            Assert.Contains("PlatformFacts.ResolvedTempRoot", source, StringComparison.Ordinal);
            Assert.Contains("OperatingSystem.IsMacOS()", source, StringComparison.Ordinal);

            var type = Assert.Single(types, t => t.Name == name && !t.IsNested);
            var test = type.GetMethod("Fixture_is_under_resolved_temp_root");
            Assert.NotNull(test);
            Assert.NotNull(test.GetCustomAttribute<FactAttribute>());
        }
    }

    // T-FIE-65 AC4-AC6: the reviewer-facing docs name the helper, the seven files and the command.
    [Fact]
    public void Os_test_docs_map_the_seven_files()
    {
        var macos = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "TESTING-ON-MACOS.md"));
        Assert.Contains("PlatformFacts.ResolvedTempRoot", macos, StringComparison.Ordinal);
        Assert.Contains("realpath", macos, StringComparison.Ordinal);
        var handover = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "HANDOVER-OS-TESTS-2.md"));
        Assert.Contains("dotnet test Fieri.slnx -c Release --filter FullyQualifiedName~OsAwareTestsTests", handover, StringComparison.Ordinal);
        var matrix = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "VERIFICATION-MATRIX.md"));
        Assert.Contains("T-FIE-65", matrix, StringComparison.Ordinal);
        foreach (var name in SevenClasses)
        {
            Assert.Contains($"`{name}.cs`", macos, StringComparison.Ordinal);
            Assert.Contains($"`{name}.cs`", handover, StringComparison.Ordinal);
            Assert.Contains($"`{name}.cs`", matrix, StringComparison.Ordinal);
        }
    }
}
