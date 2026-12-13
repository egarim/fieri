using System.Text.Json.Nodes;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

// T-FIE-09: the CLI self-check refuses to write evidence through a symbolic link, and
// ProcessPolicy.CheckProject refuses a project path whose resolved target leaves the repository.
// Both tests plant a real symbolic link. On Windows, creating one needs Developer Mode or
// administrator privileges; when the environment cannot create links the tests are skipped with
// an explicit reason instead of failing. Linux and macOS always run them.
public sealed class SymlinkRefusalTests
{
    sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = PlatformFacts.CreateTempSubdirectory("fieri-symlink-test-").FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // T-FIE-65: the fixture sits under the realpath-resolved temp root, so paths that production code resolves
    // (macOS: /var -> /private/var) compare equal to the ones this class builds.
    [Fact]
    public void Fixture_is_under_resolved_temp_root()
    {
        using var work = new TempDirectory();
        var fixture = work.Path;
        Assert.StartsWith(PlatformFacts.ResolvedTempRoot, fixture, StringComparison.Ordinal);
        Assert.Equal(fixture, PlatformFacts.RealPath(fixture));
        if (OperatingSystem.IsMacOS() && Path.GetTempPath().StartsWith("/var/folders/", StringComparison.Ordinal))
            Assert.StartsWith("/private/var/folders/", fixture, StringComparison.Ordinal);
    }

    static class SymlinkSupport
    {
        public static bool Available { get; }
        public static string Reason { get; }

        static SymlinkSupport()
        {
            var directory = PlatformFacts.CreateTempSubdirectory("fieri-symlink-probe-");
            var target = System.IO.Path.Combine(directory.FullName, "target.txt");
            var link = System.IO.Path.Combine(directory.FullName, "link.txt");
            File.WriteAllText(target, "probe");
            try
            {
                File.CreateSymbolicLink(link, target);
                Available = new FileInfo(link).LinkTarget is not null;
                Reason = Available ? "" : "The file system did not report the created link as a symbolic link.";
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                Available = false;
                Reason = ex.Message;
            }
            finally
            {
                try { directory.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>Skips only when Windows cannot create symbolic links; other platforms must run the test.</summary>
    sealed class SymlinkFactAttribute : FactAttribute
    {
        public SymlinkFactAttribute()
        {
            if (OperatingSystem.IsWindows() && !SymlinkSupport.Available)
                Skip = "Symbolic links cannot be created in this Windows environment (Developer Mode or administrator privileges are required): " + SymlinkSupport.Reason;
        }
    }

    sealed class RecordingRunner : IProcessRunner
    {
        public List<ProcessInvocation> Calls { get; } = [];

        public Task<ProcessRunResult> RunAsync(ProcessInvocation invocation, CancellationToken cancellationToken)
        {
            Calls.Add(invocation);
            return Task.FromResult(invocation.IsTest ? new ProcessRunResult(0, new TestCounts(1, 1, 0, 0)) : new ProcessRunResult(0));
        }
    }

    static string CreateLink(string linkPath, string targetPath)
    {
        File.CreateSymbolicLink(linkPath, targetPath);
        Assert.NotNull(new FileInfo(linkPath).LinkTarget);
        return linkPath;
    }

    // AC1: `self-check` with docs/self-check-evidence.json replaced by a symbolic link exits nonzero,
    // writes nothing through the link, and does not start any step.
    [SymlinkFact]
    public async Task SelfCheck_Refuses_EvidencePathSymlink()
    {
        using var work = new TempDirectory();
        var evidenceDirectory = Directory.CreateDirectory(Path.Combine(work.Path, "docs")).FullName;
        var target = Path.Combine(PlatformFacts.ResolvedTempRoot, "fieri-evidence-target-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(target, "");
        try
        {
            var evidencePath = Path.Combine(evidenceDirectory, "self-check-evidence.json");
            CreateLink(evidencePath, target);

            var runner = new RecordingRunner();
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var exit = await Program.RunAsync(["self-check"], stdout, stderr, work.Path, runner);

            Assert.NotEqual(0, exit);
            Assert.Equal(0, new FileInfo(target).Length);
            Assert.Contains("symbolic link", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.Empty(runner.Calls);
        }
        finally
        {
            try { File.Delete(target); } catch (IOException) { }
        }
    }

    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(System.IO.Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

#if DEBUG
    const string BuildConfiguration = "Debug";
#else
    const string BuildConfiguration = "Release";
#endif

    // AC1 through the real tool: starts `dotnet run --project src/Fieri.Cli -- self-check` as a separate
    // process whose working directory (the repository root the CLI checks) holds a real symbolic link at
    // docs/self-check-evidence.json. The process must exit nonzero and leave the link target untouched.
    // --no-build reuses the Fieri.Cli build that this test project already depends on, so the test does
    // not race the surrounding build; the command and its arguments are otherwise the documented ones.
    [SymlinkFact]
    public async Task DotnetRunSelfCheck_Refuses_EvidencePathSymlink()
    {
        using var work = new TempDirectory();
        using var outside = new TempDirectory();
        var target = Path.Combine(outside.Path, "target.json");
        const string original = "{\"untouched\":true}\n";
        File.WriteAllText(target, original);
        var docs = Directory.CreateDirectory(Path.Combine(work.Path, "docs")).FullName;
        CreateLink(Path.Combine(docs, "self-check-evidence.json"), target);

        var start = new System.Diagnostics.ProcessStartInfo("dotnet")
        {
            WorkingDirectory = work.Path,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in new[] { "run", "--project", Path.Combine(RepoRoot(), "src", "Fieri.Cli"), "-c", BuildConfiguration, "--no-build", "--", "self-check" })
            start.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await process.WaitForExitAsync(timeout.Token);
        var err = await stderr;
        await stdout;

        Assert.NotEqual(0, process.ExitCode);
        Assert.Contains("symbolic link", err, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(original, File.ReadAllText(target));
        Assert.NotNull(new FileInfo(Path.Combine(docs, "self-check-evidence.json")).LinkTarget);
        Assert.Single(Directory.GetFileSystemEntries(docs));
        Assert.Single(Directory.GetFileSystemEntries(outside.Path));
    }

    // AC1 (parent directory): when `docs` itself is a symbolic link to a directory outside the
    // repository, the evidence file name is a plain path but the write would leave the repository.
    [SymlinkFact]
    public async Task SelfCheck_Refuses_EvidenceDirectorySymlink()
    {
        using var work = new TempDirectory();
        using var outside = new TempDirectory();
        Directory.CreateSymbolicLink(Path.Combine(work.Path, "docs"), outside.Path);

        var check = EvidencePathPolicy.Check(work.Path, "docs/self-check-evidence.json");
        Assert.False(check.Allowed);
        Assert.Contains("outside the repository", check.Error);

        var runner = new RecordingRunner();
        var stderr = new StringWriter();
        var exit = await Program.RunAsync(["self-check"], new StringWriter(), stderr, work.Path, runner);

        Assert.NotEqual(0, exit);
        Assert.Contains("outside the repository", stderr.ToString());
        Assert.Empty(runner.Calls);
        Assert.Empty(Directory.GetFileSystemEntries(outside.Path));
    }

    // Time of check to time of use: a link planted at the evidence path after the run's first check
    // is refused by the write itself, and nothing is written through it.
    [SymlinkFact]
    public async Task EvidenceWrite_Refuses_LinkPlantedAfterCheck()
    {
        using var work = new TempDirectory();
        using var outside = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(work.Path, "docs"));
        Assert.True(EvidencePathPolicy.Check(work.Path, "docs/self-check-evidence.json").Allowed);

        var target = Path.Combine(outside.Path, "target.json");
        File.WriteAllText(target, "");
        CreateLink(Path.Combine(work.Path, "docs", "self-check-evidence.json"), target);

        var written = await EvidencePathPolicy.WriteAsync(work.Path, "docs/self-check-evidence.json", "{}\n");
        Assert.False(written.Allowed);
        Assert.Contains("symbolic link", written.Error);
        Assert.Equal(0, new FileInfo(target).Length);
        Assert.Single(Directory.GetFileSystemEntries(Path.Combine(work.Path, "docs")));

        // Control: a plain path is written, and no temporary file is left behind.
        var plain = await EvidencePathPolicy.WriteAsync(work.Path, "docs/other.json", "{}\n");
        Assert.True(plain.Allowed);
        Assert.Equal("{}\n", File.ReadAllText(Path.Combine(work.Path, "docs", "other.json")));
        Assert.Equal(2, Directory.GetFileSystemEntries(Path.Combine(work.Path, "docs")).Length);
    }

    // AC2: a project path that is inside the repository lexically but resolves through a symbolic
    // link to a target outside it is refused with an error naming the repository boundary.
    [SymlinkFact]
    public void CheckProject_Refuses_ProjectPathLeavingRepository()
    {
        using var repository = new TempDirectory();
        using var outside = new TempDirectory();
        var outsideProject = Path.Combine(outside.Path, "External.csproj");
        File.WriteAllText(outsideProject, "<Project />");

        var linkedProject = Path.Combine(repository.Path, "linked.csproj");
        CreateLink(linkedProject, outsideProject);

        var result = ProcessPolicy.CheckProject(repository.Path, "linked.csproj");
        Assert.False(result.Allowed);
        Assert.False(result.Succeeded);
        Assert.Contains("outside the repository", result.Error);

        // The positional record deconstructs to (allowed, error) as well.
        var (allowed, error) = ProcessPolicy.CheckProject(repository.Path, "linked.csproj");
        Assert.False(allowed);
        Assert.Contains("outside the repository", error);

        // A link to an outside *directory* is refused too, even when the project path itself looks inside.
        var linkedDirectory = Path.Combine(repository.Path, "externals");
        Directory.CreateSymbolicLink(linkedDirectory, outside.Path);
        var throughDirectory = ProcessPolicy.CheckProject(repository.Path, "externals/External.csproj");
        Assert.False(throughDirectory.Allowed);
        Assert.Contains("outside the repository", throughDirectory.Error);

        // Control: a project that really is inside the repository is accepted.
        var insideProject = Path.Combine(repository.Path, "Inside.csproj");
        File.WriteAllText(insideProject, "<Project />");
        var inside = ProcessPolicy.CheckProject(repository.Path, "Inside.csproj");
        Assert.True(inside.Allowed);
        Assert.Null(inside.Error);

        // Control: the same link target reached from outside the repository is still refused.
        var absolutish = Path.Combine(repository.Path, "nested", "..", "linked.csproj");
        Assert.False(ProcessPolicy.CheckProject(repository.Path, absolutish).Allowed);
    }

    // AC4: a real symbolic link inside the repository that points at a project also inside the
    // repository (directly, and through a linked directory) is accepted.
    [SymlinkFact]
    public void CheckProject_Accepts_SymlinkWhoseTargetStaysInsideRepository()
    {
        using var repository = new TempDirectory();
        var projectDirectory = Directory.CreateDirectory(Path.Combine(repository.Path, "src", "Real")).FullName;
        var realProject = Path.Combine(projectDirectory, "Real.csproj");
        File.WriteAllText(realProject, "<Project />");

        var linkedProject = Path.Combine(repository.Path, "shortcut.csproj");
        CreateLink(linkedProject, realProject);
        var direct = ProcessPolicy.CheckProject(repository.Path, "shortcut.csproj");
        Assert.True(direct.Allowed, direct.Error);
        Assert.Null(direct.Error);

        // A relative link target that stays inside is accepted as well.
        CreateLink(Path.Combine(repository.Path, "relative.csproj"), Path.Combine("src", "Real", "Real.csproj"));
        Assert.True(ProcessPolicy.CheckProject(repository.Path, "relative.csproj").Allowed);

        // A linked directory inside the repository pointing at another directory inside it.
        Directory.CreateSymbolicLink(Path.Combine(repository.Path, "alias"), projectDirectory);
        var throughDirectory = ProcessPolicy.CheckProject(repository.Path, "alias/Real.csproj");
        Assert.True(throughDirectory.Allowed, throughDirectory.Error);
    }

    // A chain longer than the hop limit fails closed instead of returning a half-resolved path.
    [SymlinkFact]
    public async Task ResolveLinks_FailsClosed_WhenLinkChainExceedsHopLimit()
    {
        using var repository = new TempDirectory();
        using var outside = new TempDirectory();
        var outsideProject = Path.Combine(outside.Path, "External.csproj");
        File.WriteAllText(outsideProject, "<Project />");
        // c0.csproj -> c1.csproj -> ... -> cN.csproj -> outside, all links lexically inside the repository.
        var count = ProcessPolicy.MaxLinkHops + 5;
        CreateLink(Path.Combine(repository.Path, $"c{count}.csproj"), outsideProject);
        for (var i = count - 1; i >= 0; i--)
            CreateLink(Path.Combine(repository.Path, $"c{i}.csproj"), Path.Combine(repository.Path, $"c{i + 1}.csproj"));

        Assert.Throws<SymbolicLinkLoopException>(() => ProcessPolicy.ResolveLinks(Path.Combine(repository.Path, "c0.csproj")));
        var result = ProcessPolicy.CheckProject(repository.Path, "c0.csproj");
        Assert.False(result.Allowed);
        Assert.Contains("Too many levels of symbolic links", result.Error);

        // A link loop is refused the same way.
        Directory.CreateSymbolicLink(Path.Combine(repository.Path, "loopA"), Path.Combine(repository.Path, "loopB"));
        Directory.CreateSymbolicLink(Path.Combine(repository.Path, "loopB"), Path.Combine(repository.Path, "loopA"));
        Assert.False(ProcessPolicy.CheckProject(repository.Path, "loopA/x.csproj").Allowed);
        Assert.False(EvidencePathPolicy.Check(repository.Path, "loopA/evidence.json").Allowed);
        var write = await EvidencePathPolicy.WriteAsync(repository.Path, "loopA/evidence.json", "{}");
        Assert.False(write.Allowed);
    }

    // A link target that goes through another link and then ".." is resolved physically, not lexically.
    [SymlinkFact]
    public void CheckProject_Refuses_LinkTargetEscapingThroughParentOfLink()
    {
        using var repository = new TempDirectory();
        using var outside = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(outside.Path, "deep"));
        File.WriteAllText(Path.Combine(outside.Path, "External.csproj"), "<Project />");
        // sub -> outside/deep ; p.csproj -> "sub/../External.csproj" (lexically repo/External.csproj, physically outside).
        Directory.CreateSymbolicLink(Path.Combine(repository.Path, "sub"), Path.Combine(outside.Path, "deep"));
        File.WriteAllText(Path.Combine(repository.Path, "External.csproj"), "<Project />");
        CreateLink(Path.Combine(repository.Path, "p.csproj"), "sub" + Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar + "External.csproj");

        var result = ProcessPolicy.CheckProject(repository.Path, "p.csproj");
        Assert.False(result.Allowed);
        Assert.Contains("outside the repository", result.Error);
    }

    static string WriteMode600Key(string directory, string name)
    {
        var path = System.IO.Path.Combine(directory, name);
        File.WriteAllText(path, Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)) + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return path;
    }

    // T-FIE-17: a review file is written through the same safe write as evidence. A symbolic link
    // planted at "<evidence>.review.json" is refused and its target is left untouched; without the
    // link the same review is written normally.
    [SymlinkFact]
    public async Task Review_Refuses_ReviewPathSymlink()
    {
        using var work = new TempDirectory();
        using var outside = new TempDirectory();
        var evidencePath = System.IO.Path.Combine(work.Path, "signed.json");
        var runKeyPath = WriteMode600Key(work.Path, "run.key");
        var reviewerKeyPath = WriteMode600Key(work.Path, "reviewer.key");

        var evidence = new JsonObject
        {
            ["schemaVersion"] = "1.0",
            ["plan"] = "examples/echo.json",
            ["planHash"] = new string('a', 64),
            ["commit"] = new string('b', 40),
        };
        using (var runKey = SigningKey.Load(runKeyPath)) EvidenceSigning.Sign(evidence, runKey);
        File.WriteAllText(evidencePath, evidence.ToJsonString() + "\n");

        var reviewPath = System.IO.Path.Combine(work.Path, "signed.review.json");
        var target = System.IO.Path.Combine(outside.Path, "target.json");
        const string original = "{\"untouched\":true}\n";
        File.WriteAllText(target, original);
        CreateLink(reviewPath, target);

        var stderr = new StringWriter();
        var exit = await Program.RunAsync(
            ["review", evidencePath, "--key", reviewerKeyPath], new StringWriter(), stderr, work.Path, new RecordingRunner());

        Assert.NotEqual(0, exit);
        Assert.Contains("symbolic link", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(original, File.ReadAllText(target));
        Assert.NotNull(new FileInfo(reviewPath).LinkTarget);

        // Control: without the link the same review is written.
        File.Delete(reviewPath);
        var controlOut = new StringWriter();
        var controlErr = new StringWriter();
        var controlExit = await Program.RunAsync(
            ["review", evidencePath, "--key", reviewerKeyPath], controlOut, controlErr, work.Path, new RecordingRunner());
        Assert.True(controlExit == 0, controlErr.ToString());
        Assert.True(File.Exists(reviewPath));
        var review = JsonNode.Parse(File.ReadAllText(reviewPath))!.AsObject();
        Assert.Equal("review", review["kind"]!.GetValue<string>());
    }
}
