using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fieri.Core;
using Fieri.Mcp;
using Xunit;
using Cli = Fieri.Cli.Program;

// T-FIE-34: Fieri.Code.Apply applies an already-approved patch on a new local agent/change-* branch with one
// hooks-off commit, never pushes, and leaves the repository exactly as it was on any refusal or failed commit.
// Every test works on a fresh temporary git repository (real git, no network, no remote).
public sealed class CodeApplyTests : IDisposable
{
    readonly DirectoryInfo dir = PlatformFacts.CreateTempSubdirectory("fieri-codeapply-");

    // T-FIE-65: the fixture sits under the realpath-resolved temp root, so paths that production code resolves
    // (macOS: /var -> /private/var) compare equal to the ones this class builds.
    [Fact]
    public void Fixture_is_under_resolved_temp_root()
    {
        var fixture = dir.FullName;
        Assert.StartsWith(PlatformFacts.ResolvedTempRoot, fixture, StringComparison.Ordinal);
        Assert.Equal(fixture, PlatformFacts.RealPath(fixture));
        if (OperatingSystem.IsMacOS() && Path.GetTempPath().StartsWith("/var/folders/", StringComparison.Ordinal))
            Assert.StartsWith("/private/var/folders/", fixture, StringComparison.Ordinal);
    }
    readonly string repo;

    const string Original = "line one\nline two\nline three\n";

    // A clean patch against hello.txt as committed by the constructor.
    const string GoodPatch = """
        diff --git a/hello.txt b/hello.txt
        --- a/hello.txt
        +++ b/hello.txt
        @@ -1,3 +1,3 @@
         line one
        -line two
        +line 2
         line three
        diff --git a/added.txt b/added.txt
        new file mode 100644
        --- /dev/null
        +++ b/added.txt
        @@ -0,0 +1 @@
        +added by the approved patch

        """;

    public CodeApplyTests()
    {
        repo = Path.Combine(dir.FullName, "repo");
        Directory.CreateDirectory(repo);
        Git("init", "-q", "-b", "main");
        Git("config", "user.name", "Fieri Test");
        Git("config", "user.email", "fieri-test@example.invalid");
        Git("config", "commit.gpgSign", "false");
        File.WriteAllText(Path.Combine(repo, "hello.txt"), Original);
        Directory.CreateDirectory(Path.Combine(repo, "real"));
        File.WriteAllText(Path.Combine(repo, "real", "inside.txt"), "inside\n");
        Git("add", "-A");
        Git("commit", "-q", "-m", "base");
    }

    public void Dispose()
    {
        foreach (var file in dir.EnumerateFiles("*", SearchOption.AllDirectories))
            file.Attributes = FileAttributes.Normal;
        dir.Delete(recursive: true);
    }

    string Git(params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = repo, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) start.ArgumentList.Add(a);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        using var p = Process.Start(start)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)} failed: {stderr.Result}");
        return stdout.Result;
    }

    string Head() => Git("rev-parse", "HEAD").Trim();
    string MainCommit() => Git("rev-parse", "refs/heads/main").Trim();
    string[] Branches() => Git("for-each-ref", "--format=%(refname) %(objectname)", "refs/heads").Split('\n', StringSplitOptions.RemoveEmptyEntries);

    // HEAD, the branch list, the index and the working tree (every file outside .git with its content).
    sealed record Snapshot(string HeadRef, string Head, string Branches, string Index, string Status, string Tree);

    Snapshot Take()
    {
        var tree = new StringBuilder();
        foreach (var file in Directory.EnumerateFileSystemEntries(repo, "*", SearchOption.AllDirectories)
                     .Where(f => !Path.GetRelativePath(repo, f).Split(Path.DirectorySeparatorChar).Contains(".git"))
                     .OrderBy(f => f, StringComparer.Ordinal))
        {
            var info = new FileInfo(file);
            tree.Append(Path.GetRelativePath(repo, file)).Append(" -> ");
            if (info.LinkTarget is not null) tree.Append("link:").Append(info.LinkTarget);
            else if (Directory.Exists(file)) tree.Append("dir");
            else tree.Append(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))));
            tree.Append('\n');
        }
        return new(Git("symbolic-ref", "HEAD").Trim(), Head(), string.Join('\n', Branches()),
            Git("ls-files", "--stage") + Git("diff", "--cached"), Git("status", "--porcelain=v1", "--untracked-files=all"), tree.ToString());
    }

    CodeApplyResult Apply(string patch, string branch = "", bool push = false) =>
        CodeApply.Apply(repo, new CodeApplyRequest(patch, branch, "Apply approved change", push));

    void AssertRefusedUnchanged(string patch, string expectedCode, string branch = "", bool push = false)
    {
        var before = Take();
        var result = Apply(patch, branch, push);
        Assert.False(result.Applied, result.Message);
        Assert.Equal(expectedCode, result.Code);
        Assert.Null(result.Commit);
        Assert.False(result.Pushed);
        Assert.Equal(before, Take());
    }

    static string NewFilePatch(string path, string header = "") => $"""
        diff --git a/{path} b/{path}
        new file mode 100644{header}
        --- /dev/null
        +++ b/{path}
        @@ -0,0 +1 @@
        +planted

        """;

    [Fact]
    public void Apply_success_makes_one_local_commit_on_agent_change_branch()
    {
        // A pre-commit hook that would block the commit and leave a marker if it ran.
        var marker = Path.Combine(dir.FullName, "hook-ran.marker");
        var hook = Path.Combine(repo, ".git", "hooks", "pre-commit");
        File.WriteAllText(hook, $"#!/bin/sh\necho ran > '{marker}'\nexit 1\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Assert.Equal("", Git("remote").Trim());
        var main = MainCommit();
        var branchesBefore = Branches();

        var result = Apply(GoodPatch);

        Assert.True(result.Applied, result.Message);
        Assert.Equal(CodeApplyCodes.Applied, result.Code);
        Assert.StartsWith("agent/change-", result.Branch);
        // Exactly one new local branch, named agent/change-*.
        var branchesAfter = Branches();
        var added = Assert.Single(branchesAfter.Except(branchesBefore));
        Assert.StartsWith("refs/heads/agent/change-", added);
        Assert.Equal(branchesBefore.Length + 1, branchesAfter.Length);
        // Exactly one new commit on it, whose parent is the original main commit.
        Assert.Equal("1", Git("rev-list", "--count", $"main..{result.Branch}").Trim());
        Assert.Equal(result.Commit, Git("rev-parse", result.Branch!).Trim());
        Assert.Equal(main, Git("rev-parse", $"{result.Branch}~1").Trim());
        Assert.Equal(main, result.BaseCommit);
        Assert.Equal("Apply approved change", Git("log", "-1", "--format=%s", result.Branch!).Trim());
        Assert.Equal("line one\nline 2\nline three\n", Git("show", $"{result.Branch}:hello.txt"));
        // main still points at its original commit.
        Assert.Equal(main, MainCommit());
        Assert.Equal(Original, Git("show", "main:hello.txt"));
        // Hooks off: the blocking hook neither ran nor blocked the commit.
        Assert.False(File.Exists(marker), "the pre-commit hook ran");
        // No remote before or after, and the result reports no push.
        Assert.Equal("", Git("remote").Trim());
        Assert.False(result.Pushed);
        Assert.False(CodeApplyCapability.ToJson(result).GetProperty("pushed").GetBoolean());
        Assert.Equal("", Git("status", "--porcelain=v1", "--untracked-files=all"));
    }

    [Fact]
    public void Apply_success_uses_the_named_agent_change_branch()
    {
        var result = Apply(GoodPatch, "agent/change-named-1");
        Assert.True(result.Applied, result.Message);
        Assert.Equal("agent/change-named-1", result.Branch);
        Assert.Equal(result.Commit, Git("rev-parse", "refs/heads/agent/change-named-1").Trim());
    }

    [Theory]
    [InlineData("main")]
    [InlineData("feature/x")]
    [InlineData("agent/change-")]
    [InlineData("agent/change-a..b")]
    [InlineData("refs/heads/agent/change-x")]
    public void Branch_outside_agent_change_is_refused_and_repo_unchanged(string branch) =>
        AssertRefusedUnchanged(GoodPatch, CodeApplyCodes.BranchNotAllowed, branch);

    [Fact]
    public void Existing_branch_is_refused_and_repo_unchanged()
    {
        Git("branch", "agent/change-existing");
        AssertRefusedUnchanged(GoodPatch, CodeApplyCodes.BranchExists, "agent/change-existing");
    }

    [Fact]
    public void Push_request_is_refused_and_repo_unchanged() =>
        AssertRefusedUnchanged(GoodPatch, CodeApplyCodes.PushNotAllowed, "agent/change-push", push: true);

    [Fact]
    public void Path_with_parent_segment_is_refused()
    {
        AssertRefusedUnchanged(NewFilePatch("../outside.txt"), CodeApplyCodes.PathParent);
        AssertRefusedUnchanged(NewFilePatch("real/../../outside.txt"), CodeApplyCodes.PathParent);
        Assert.False(File.Exists(Path.Combine(dir.FullName, "outside.txt")));
    }

    [Fact]
    public void Absolute_path_is_refused()
    {
        var target = Path.Combine(dir.FullName, "absolute.txt");
        var patch = $"""
            diff --git a/{target} b/{target}
            new file mode 100644
            --- /dev/null
            +++ {target}
            @@ -0,0 +1 @@
            +planted

            """;
        AssertRefusedUnchanged(patch, CodeApplyCodes.PathAbsolute);
        Assert.False(File.Exists(target));
    }

    [Fact]
    public void Path_inside_git_folder_is_refused()
    {
        AssertRefusedUnchanged(NewFilePatch(".git/hooks/post-commit"), CodeApplyCodes.PathGit);
        AssertRefusedUnchanged(NewFilePatch("real/.GIT/config"), CodeApplyCodes.PathGit);
        Assert.False(File.Exists(Path.Combine(repo, ".git", "hooks", "post-commit")));
    }

    [Fact]
    public void Path_through_symlink_is_refused()
    {
        // A committed symlink to a folder; the patch writes through it, and also at the link itself.
        Directory.CreateSymbolicLink(Path.Combine(repo, "link"), "real");
        Git("add", "link");
        Git("commit", "-q", "-m", "link");
        AssertRefusedUnchanged(NewFilePatch("link/through.txt"), CodeApplyCodes.PathSymlink);
        var atLink = """
            diff --git a/link b/link
            --- a/link
            +++ b/link
            @@ -1 +1 @@
            -real
            \ No newline at end of file
            +elsewhere
            \ No newline at end of file

            """;
        AssertRefusedUnchanged(atLink, CodeApplyCodes.PathSymlink);
        Assert.False(File.Exists(Path.Combine(repo, "real", "through.txt")));
    }

    [Fact]
    public void Patch_creating_a_symlink_is_refused()
    {
        var patch = """
            diff --git a/newlink b/newlink
            new file mode 120000
            --- /dev/null
            +++ b/newlink
            @@ -0,0 +1 @@
            +/etc
            \ No newline at end of file

            """;
        AssertRefusedUnchanged(patch, CodeApplyCodes.PathSymlink);
    }

    [Fact]
    public void Dirty_tree_is_refused_and_unchanged()
    {
        File.WriteAllText(Path.Combine(repo, "hello.txt"), "uncommitted edit\n");
        var status = Git("status", "--porcelain=v1", "--untracked-files=all");
        AssertRefusedUnchanged(GoodPatch, CodeApplyCodes.DirtyTree);
        Assert.Equal(status, Git("status", "--porcelain=v1", "--untracked-files=all"));
        Assert.Equal("uncommitted edit\n", File.ReadAllText(Path.Combine(repo, "hello.txt")));
        Assert.False(File.Exists(Path.Combine(repo, "added.txt")));
    }

    [Fact]
    public void Untracked_file_counts_as_dirty()
    {
        File.WriteAllText(Path.Combine(repo, "untracked.txt"), "new\n");
        AssertRefusedUnchanged(GoodPatch, CodeApplyCodes.DirtyTree);
    }

    [Fact]
    public void Hunk_mismatch_is_refused_and_unchanged()
    {
        var patch = GoodPatch.Replace(" line one\n", " line ONE (not in the base)\n");
        var status = Git("status", "--porcelain=v1", "--untracked-files=all");
        AssertRefusedUnchanged(patch, CodeApplyCodes.HunkMismatch);
        Assert.Equal(status, Git("status", "--porcelain=v1", "--untracked-files=all"));
        Assert.Equal(Original, File.ReadAllText(Path.Combine(repo, "hello.txt")));
        Assert.False(File.Exists(Path.Combine(repo, "added.txt")));
    }

    [Fact]
    public void Malformed_patch_is_refused()
    {
        AssertRefusedUnchanged("this is not a patch\n", CodeApplyCodes.InvalidPatch);
        AssertRefusedUnchanged("", CodeApplyCodes.InvalidPatch);
    }

    [Fact]
    public void Failed_commit_rolls_back_to_the_pre_apply_state()
    {
        var before = Take();
        var main = MainCommit();
        // A held index lock makes git unable to write the index, so the apply-and-commit phase fails.
        var lockFile = Path.Combine(repo, ".git", "index.lock");
        File.WriteAllText(lockFile, "");
        CodeApplyResult result;
        try { result = Apply(GoodPatch, "agent/change-locked"); }
        finally { File.Delete(lockFile); }

        Assert.False(result.Applied);
        Assert.Equal(CodeApplyCodes.CommitFailed, result.Code);
        Assert.DoesNotContain("INCOMPLETELY", result.Message);
        Assert.Equal("refs/heads/main", Git("symbolic-ref", "HEAD").Trim());
        Assert.Equal(main, MainCommit());
        Assert.DoesNotContain(Branches(), b => b.StartsWith("refs/heads/agent/change-", StringComparison.Ordinal));
        Assert.Equal(before, Take());
    }

    [Fact]
    public void Failure_at_commit_itself_rolls_back_applied_changes()
    {
        // No identity is available to git commit (useConfigOnly with an empty name), so the commit step fails
        // after the patch was applied to index and work tree; the rollback must undo the apply.
        Git("config", "user.useConfigOnly", "true");
        Git("config", "user.name", "");
        Git("config", "user.email", "");
        var before = Take();
        var result = Apply(GoodPatch, "agent/change-noident");
        Assert.False(result.Applied);
        Assert.Equal(CodeApplyCodes.CommitFailed, result.Code);
        Assert.Contains("git commit failed", result.Message);
        Assert.DoesNotContain("INCOMPLETELY", result.Message);
        Assert.Equal(before, Take());
        Assert.False(File.Exists(Path.Combine(repo, "added.txt")));
    }

    [Fact]
    public void Rollback_restores_only_the_patch_paths_and_keeps_concurrent_work()
    {
        // A smudge filter on hello.txt runs while the patch is written and creates an unrelated untracked file and
        // edits an unrelated tracked file, standing in for a concurrent edit during the write window. The commit then
        // fails (no identity); the rollback must undo the patch but leave that other work alone.
        File.WriteAllText(Path.Combine(repo, ".gitattributes"), "hello.txt filter=probe\n");
        Git("add", ".gitattributes");
        Git("commit", "-q", "-m", "attributes");
        Git("config", "filter.probe.clean", "cat");
        Git("config", "filter.probe.smudge", "sh -c \"echo concurrent > concurrent.txt; echo edited > real/inside.txt; cat\"");
        Git("config", "user.useConfigOnly", "true");
        Git("config", "user.name", "");
        Git("config", "user.email", "");
        var main = MainCommit();

        var result = Apply(GoodPatch, "agent/change-concurrent");
        Assert.False(result.Applied);
        Assert.Equal(CodeApplyCodes.CommitFailed, result.Code);
        Assert.DoesNotContain("INCOMPLETELY", result.Message);
        Assert.Equal("refs/heads/main", Git("symbolic-ref", "HEAD").Trim());
        Assert.Equal(main, MainCommit());
        Assert.DoesNotContain(Branches(), b => b.StartsWith("refs/heads/agent/change-", StringComparison.Ordinal));
        Assert.Equal(Original, File.ReadAllText(Path.Combine(repo, "hello.txt")));
        Assert.False(File.Exists(Path.Combine(repo, "added.txt")));
        // The concurrent work outside the patch's paths survives the rollback.
        Assert.Equal("concurrent\n", File.ReadAllText(Path.Combine(repo, "concurrent.txt")));
        Assert.Equal("edited\n", File.ReadAllText(Path.Combine(repo, "real", "inside.txt")));
        Assert.Equal(" M real/inside.txt\n?? concurrent.txt\n", Git("status", "--porcelain=v1", "--untracked-files=all"));
    }

    [Fact]
    public void Rollback_removes_directories_the_patch_created()
    {
        Git("config", "user.useConfigOnly", "true");
        Git("config", "user.name", "");
        Git("config", "user.email", "");
        var before = Take();
        var result = Apply(NewFilePatch("deep/nested/new.txt"), "agent/change-dirs");
        Assert.False(result.Applied);
        Assert.Equal(CodeApplyCodes.CommitFailed, result.Code);
        Assert.DoesNotContain("INCOMPLETELY", result.Message);
        Assert.False(Directory.Exists(Path.Combine(repo, "deep")));
        Assert.Equal(before, Take());
    }

    [Fact]
    public void Start_folder_below_the_repository_top_level_is_refused()
    {
        // The policy grants the start folder; writing the enclosing repository would go outside that grant.
        var before = Take();
        var result = CodeApply.Apply(Path.Combine(repo, "real"), new CodeApplyRequest(GoodPatch, "", "Apply approved change", false));
        Assert.False(result.Applied);
        Assert.Equal(CodeApplyCodes.NotRepositoryRoot, result.Code);
        Assert.Null(result.Commit);
        Assert.Equal(before, Take());
    }

    [Fact]
    public async Task Executor_refuses_apply_from_a_subfolder_granted_by_the_policy()
    {
        var sub = Path.Combine(repo, "real");
        var registry = new CapabilityRegistry();
        CodeApplyCapability.Register(registry, sub);
        var policy = RunPolicy.Parse(PolicyJson([CodeApplyCapability.Name], sub), sub);
        var plan = PlanCodec.Parse(ApplyPlan().Replace(JsonEncodedText.Encode(repo).ToString(), JsonEncodedText.Encode(sub).ToString()));
        Assert.Null(CodeApplyCapability.PolicyRefusal(plan, sub, policy));
        var before = Take();
        var evidence = await new PlanExecutor(registry).ExecuteAsync(plan, null, null, policy);
        Assert.NotEqual(ExecutionStatus.Completed, evidence.Status);
        if (evidence.Steps.Count > 0)
            Assert.Contains("[not-repository-root]", Assert.Single(evidence.Steps).Error);
        Assert.DoesNotContain(Branches(), b => b.StartsWith("refs/heads/agent/change-", StringComparison.Ordinal));
        Assert.Equal(before, Take());
    }

    // ---- Policy and registration ----

    const string ApplyPlanTemplate = """
        {
          "rights": { "writeRoot": "__REPO__" },
          "steps": [
            { "id": "apply", "capability": "Fieri.Code.Apply",
              "effects": { "writes": ["hello.txt", "added.txt"] },
              "arguments": { "patch": __PATCH__, "branch": "agent/change-plan", "message": "Approved change", "push": false } }
          ]
        }
        """;

    string ApplyPlan() => ApplyPlanTemplate
        .Replace("__REPO__", JsonEncodedText.Encode(repo).ToString())
        .Replace("__PATCH__", JsonSerializer.Serialize(GoodPatch));

    string PolicyJson(string[] capabilities, string writeRoot) => new JsonObject
    {
        ["allowedCapabilities"] = new JsonArray(capabilities.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()),
        ["writeRoots"] = new JsonArray(writeRoot),
        ["network"] = false,
    }.ToJsonString();

    async Task<(int Exit, string Out, string Err)> RunCli(string? policyJson)
    {
        var planPath = Path.Combine(dir.FullName, "plan.json");
        File.WriteAllText(planPath, ApplyPlan());
        var args = new List<string> { "run", planPath };
        if (policyJson is not null)
        {
            var policyPath = Path.Combine(dir.FullName, "policy.json");
            File.WriteAllText(policyPath, policyJson);
            args.AddRange(["--policy", policyPath]);
        }
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await Cli.RunAsync(args.ToArray(), stdout, stderr, repo);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    async Task<(bool IsError, JsonObject Body)> RunMcp(RunPolicy? policy)
    {
        var call = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "run_plan", ["arguments"] = JsonNode.Parse(ApplyPlan()) },
        };
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(call.ToJsonString() + "\n"));
        using var output = new MemoryStream();
        await new McpServer(policy, repo, new StringWriter()).RunAsync(input, output);
        var response = Assert.Single(Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        var result = JsonNode.Parse(response)!["result"]!.AsObject();
        return ((bool)result["isError"]!, JsonNode.Parse((string)result["content"]![0]!["text"]!)!.AsObject());
    }

    [Fact]
    public async Task Cli_denies_apply_without_a_write_grant_and_runs_it_with_one()
    {
        var before = Take();
        // No policy, capability not allowed, and a write root that does not contain the repository: all denied.
        foreach (var policy in new string?[]
                 {
                     null,
                     PolicyJson(["Fieri.Process.Run"], dir.FullName),
                     PolicyJson([CodeApplyCapability.Name], Path.Combine(dir.FullName, "elsewhere")),
                 })
        {
            var denied = await RunCli(policy);
            Assert.Equal(1, denied.Exit);
            Assert.Contains("Refused", denied.Err);
            Assert.Equal(before, Take());
        }

        var granted = await RunCli(PolicyJson([CodeApplyCapability.Name], dir.FullName));
        Assert.True(granted.Exit == 0, granted.Err + granted.Out);
        var manifest = JsonNode.Parse(granted.Out)!.AsObject();
        Assert.Equal("Completed", (string?)manifest["status"]);
        Assert.Equal("write", (string?)manifest["capabilities"]![0]!["effect"]);
        Assert.Equal("1", Git("rev-list", "--count", "main..agent/change-plan").Trim());
        Assert.Equal(before.Head, MainCommit());
        Assert.Equal("", Git("remote").Trim());
    }

    [Fact]
    public async Task Mcp_denies_apply_without_a_write_grant_and_runs_it_with_one()
    {
        var before = Take();
        foreach (var policy in new RunPolicy?[]
                 {
                     null,
                     RunPolicy.Parse(PolicyJson(["echo"], dir.FullName), dir.FullName),
                     RunPolicy.Parse(PolicyJson([CodeApplyCapability.Name], Path.Combine(dir.FullName, "elsewhere")), dir.FullName),
                 })
        {
            var (isError, body) = await RunMcp(policy);
            Assert.True(isError || (string?)body["status"] == "Refused", body.ToJsonString());
            Assert.NotEqual("Completed", (string?)body["status"]);
            Assert.Equal(before, Take());
        }

        var granted = await RunMcp(RunPolicy.Parse(PolicyJson([CodeApplyCapability.Name], dir.FullName), dir.FullName));
        Assert.False(granted.IsError, granted.Body.ToJsonString());
        Assert.Equal("Completed", (string?)granted.Body["status"]);
        Assert.Equal("1", Git("rev-list", "--count", "main..agent/change-plan").Trim());
        Assert.Equal(before.Head, MainCommit());
    }

    [Fact]
    public async Task Capability_is_registered_for_cli_and_mcp_and_unknown_capabilities_stay_denied()
    {
        var policy = RunPolicy.Parse(PolicyJson([CodeApplyCapability.Name, "Fieri.Code.Unknown"], dir.FullName), dir.FullName);
        var cliRegistry = Cli.BuildTypedRegistry(repo, policy, new ProcessToolRunner(TextWriter.Null), new ProcessToolRunner(TextWriter.Null));
        var mcpRegistry = new McpServer(policy, repo, TextWriter.Null).BuildRegistry(null);
        foreach (var registry in new[] { cliRegistry, mcpRegistry })
        {
            var descriptor = registry.Describe(CodeApplyCapability.Name);
            Assert.NotNull(descriptor);
            Assert.Equal(CapabilityEffect.Write, descriptor!.Effect);
            Assert.Equal(CodeApplyCapability.InputSchema, descriptor.InputSchema);
            Assert.Null(registry.Describe("Fieri.Code.Unknown"));

            // A plan naming an unknown capability is still denied, even when the policy lists it.
            var unknown = PlanCodec.Parse("""{ "steps": [ { "id": "u", "capability": "Fieri.Code.Unknown", "arguments": {} } ] }""");
            var evidence = await new PlanExecutor(registry).ExecuteAsync(unknown, null, null, policy);
            Assert.Equal(ExecutionStatus.UnknownCapability, evidence.Status);
            Assert.Empty(evidence.Steps);
        }

        // Without Fieri.Code.Apply in allowedCapabilities the executor itself denies the step in preflight.
        var narrow = RunPolicy.Parse(PolicyJson(["echo"], dir.FullName), dir.FullName);
        var denied = await new PlanExecutor(cliRegistry).ExecuteAsync(PlanCodec.Parse(ApplyPlan()), null, null, narrow);
        Assert.Equal(ExecutionStatus.PolicyDenied, denied.Status);
        Assert.Empty(denied.Steps);
        Assert.Null(CodeApplyCapability.PolicyRefusal(PlanCodec.Parse(ApplyPlan()), repo, policy));
        Assert.NotNull(CodeApplyCapability.PolicyRefusal(PlanCodec.Parse(ApplyPlan()), repo, narrow));
    }

    [Fact]
    public async Task Refusal_through_the_executor_is_a_failed_step_with_the_refusal_code()
    {
        var registry = new CapabilityRegistry();
        CodeApplyCapability.Register(registry, repo);
        var plan = PlanCodec.Parse(ApplyPlan().Replace("agent/change-plan", "main"));
        var before = Take();
        var evidence = await new PlanExecutor(registry).ExecuteAsync(plan);
        Assert.Equal(ExecutionStatus.StepFailed, evidence.Status);
        var step = Assert.Single(evidence.Steps);
        Assert.Contains("[branch-not-allowed]", step.Error);
        Assert.Equal(CodeApplyCodes.BranchNotAllowed, step.Output!.Value.GetProperty("code").GetString());
        Assert.False(step.Output!.Value.GetProperty("pushed").GetBoolean());
        Assert.Equal(before, Take());
    }
}
