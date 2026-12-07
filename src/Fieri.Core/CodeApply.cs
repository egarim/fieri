using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace Fieri.Core;

// T-FIE-34: Fieri.Code.Apply (Write effect). Applies an already-approved unified diff to a new local
// agent/change-* branch and makes exactly one local commit with every git hook disabled. It never pushes,
// fetches or touches a remote, never moves main or any other existing branch, and never approves, generates
// or scores a patch (R-NOREG1): approval happens before the plan is run, outside this capability.
// Every check runs before anything is written; a refusal changes nothing, and a failure after the first write
// (branch, apply or commit) is rolled back so HEAD, the branch list, and the index and work tree of the patch's paths
// are as before; nothing outside the patch's paths is reset. The start folder must be the repository top level, so the
// folder the policy grants and the folder written are the same.
// Git runs as a separate process with an argument list (no shell). This is not a security boundary (R-SEC1).

/// <summary>The outcome of one <see cref="CodeApply.Apply"/> call. <see cref="Pushed"/> is always false.</summary>
public sealed record CodeApplyResult(
    bool Applied, string Code, string Message, string? Branch, string? Commit, string? BaseCommit)
{
    /// <summary>Fieri.Code.Apply never pushes; the result says so explicitly.</summary>
    public bool Pushed => false;
}

/// <summary>A request to apply an approved patch. An empty <see cref="Branch"/> lets Fieri name the branch.</summary>
public sealed record CodeApplyRequest(string Patch, string Branch, string Message, bool Push);

/// <summary>Stable codes returned by <see cref="CodeApply.Apply"/>.</summary>
public static class CodeApplyCodes
{
    public const string Applied = "applied";
    public const string PushNotAllowed = "push-not-allowed";
    public const string BranchNotAllowed = "branch-not-allowed";
    public const string BranchExists = "branch-exists";
    public const string InvalidPatch = "invalid-patch";
    public const string InvalidMessage = "invalid-message";
    public const string NotARepository = "not-a-repository";
    public const string NotRepositoryRoot = "not-repository-root";
    public const string DetachedHead = "detached-head";
    public const string PathParent = "path-parent";
    public const string PathAbsolute = "path-absolute";
    public const string PathGit = "path-git";
    public const string PathSymlink = "path-symlink";
    public const string PathInvalid = "path-invalid";
    public const string DirtyTree = "dirty-tree";
    public const string HunkMismatch = "hunk-mismatch";
    public const string CommitFailed = "commit-failed";
}

public static class CodeApply
{
    /// <summary>Only branches of this form are created.</summary>
    public const string BranchPrefix = "agent/change-";

    /// <summary>Patches larger than this are refused.</summary>
    public const int MaxPatchBytes = 1024 * 1024;

    /// <summary>Commit messages larger than this are refused.</summary>
    public const int MaxMessageBytes = 8 * 1024;

    public const string DefaultMessage = "Apply approved patch (Fieri.Code.Apply)";

    static readonly Regex BranchShape = new(@"^agent/change-[A-Za-z0-9][A-Za-z0-9._-]{0,99}$", RegexOptions.CultureInvariant);
    static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Applies <paramref name="request"/> to the git repository that contains <paramref name="repository"/>.
    /// Returns a refusal (Applied false, a code from <see cref="CodeApplyCodes"/>) without writing anything when a
    /// check fails, and a rolled-back <see cref="CodeApplyCodes.CommitFailed"/> when a git write step fails.
    /// </summary>
    public static CodeApplyResult Apply(string repository, CodeApplyRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(request);
        CodeApplyResult Refuse(string code, string message, string? branch = null, string? baseCommit = null) =>
            new(false, code, message, branch, null, baseCommit);

        // 1. The request itself.
        if (request.Push)
            return Refuse(CodeApplyCodes.PushNotAllowed, "Fieri.Code.Apply never pushes; a request with \"push\": true is refused.");
        var patch = request.Patch ?? "";
        if (patch.Length == 0 || patch.Contains('\0'))
            return Refuse(CodeApplyCodes.InvalidPatch, "The patch is empty or contains a NUL character.");
        if (Encoding.UTF8.GetByteCount(patch) > MaxPatchBytes)
            return Refuse(CodeApplyCodes.InvalidPatch, $"The patch is larger than {MaxPatchBytes} bytes.");
        var message = string.IsNullOrWhiteSpace(request.Message) ? DefaultMessage : request.Message;
        if (message.Contains('\0') || Encoding.UTF8.GetByteCount(message) > MaxMessageBytes)
            return Refuse(CodeApplyCodes.InvalidMessage, $"The commit message contains a NUL character or is larger than {MaxMessageBytes} bytes.");
        var branch = string.IsNullOrEmpty(request.Branch) ? GeneratedBranch(patch) : request.Branch;
        if (BranchRefusal(branch) is { } branchError)
            return Refuse(CodeApplyCodes.BranchNotAllowed, branchError, branch);

        using var git = new Git(repository);
        // 2. The repository: a work tree on a named branch with at least one commit.
        var top = git.Run(cancellationToken, "rev-parse", "--show-toplevel");
        if (top.Exit != 0 || string.IsNullOrWhiteSpace(top.Out))
            return Refuse(CodeApplyCodes.NotARepository, $"'{repository}' is not inside a git work tree.", branch);
        // The policy grants the Write effect for the start folder, so the start folder must be the repository's top
        // level: otherwise the branch, the commit and the patch paths would land in an ancestor the policy did not grant.
        var prefix = git.Run(cancellationToken, "rev-parse", "--show-prefix");
        if (prefix.Exit != 0 || prefix.Out.Trim().Length > 0)
            return Refuse(CodeApplyCodes.NotRepositoryRoot,
                $"'{repository}' is not the top level of its git repository ('{top.Out.Trim()}'); Fieri.Code.Apply writes only a repository whose top level is the start folder.", branch);
        git.UseRoot(top.Out.Trim());
        var headRef = git.Run(cancellationToken, "symbolic-ref", "-q", "HEAD");
        if (headRef.Exit != 0)
            return Refuse(CodeApplyCodes.DetachedHead, "HEAD is detached; Fieri.Code.Apply branches only from a named branch.", branch);
        var originalRef = headRef.Out.Trim();
        var head = git.Run(cancellationToken, "rev-parse", "--verify", "-q", "HEAD^{commit}");
        if (head.Exit != 0)
            return Refuse(CodeApplyCodes.NotARepository, "The repository has no commit to branch from.", branch);
        var baseCommit = head.Out.Trim();
        if (git.Run(cancellationToken, "check-ref-format", "--branch", branch).Exit != 0)
            return Refuse(CodeApplyCodes.BranchNotAllowed, $"'{branch}' is not a valid git branch name.", branch, baseCommit);
        if (git.Run(cancellationToken, "show-ref", "--verify", "-q", "refs/heads/" + branch).Exit == 0)
            return Refuse(CodeApplyCodes.BranchExists, $"Branch '{branch}' already exists; Fieri.Code.Apply only creates new branches.", branch, baseCommit);

        // 3. Every path the patch names, as read from its headers and as git itself reads it.
        var paths = PatchPaths(patch, out var headerRefusal);
        if (headerRefusal is not null)
            return Refuse(headerRefusal.Value.Code, headerRefusal.Value.Message, branch, baseCommit);
        if (paths.Count == 0)
            return Refuse(CodeApplyCodes.InvalidPatch, "The patch names no file.", branch, baseCommit);
        foreach (var path in paths)
            if (PathRefusal(git.Root, path) is { } refusal)
                return Refuse(refusal.Code, refusal.Message, branch, baseCommit);
        var numstat = git.Run(cancellationToken, "apply", "--numstat", "-z", git.PatchFile(patch));
        if (numstat.Exit != 0)
            return Refuse(CodeApplyCodes.InvalidPatch, $"git cannot read the patch: {FirstLine(numstat.Err)}", branch, baseCommit);
        foreach (var path in NumstatPaths(numstat.Out))
        {
            if (PathRefusal(git.Root, path) is { } refusal)
                return Refuse(refusal.Code, refusal.Message, branch, baseCommit);
            if (!paths.Contains(path, StringComparer.Ordinal)) paths = [.. paths, path];
        }

        // 4. A clean tree, and a patch whose context matches the base content.
        var status = git.Run(cancellationToken, "status", "--porcelain=v1", "--untracked-files=all");
        if (status.Exit != 0)
            return Refuse(CodeApplyCodes.NotARepository, $"git status failed: {FirstLine(status.Err)}", branch, baseCommit);
        if (status.Out.Length > 0)
            return Refuse(CodeApplyCodes.DirtyTree, "The working tree or index has uncommitted changes; commit or stash them first.", branch, baseCommit);
        var check = git.Run(cancellationToken, "apply", "--check", "--index", git.PatchFile(patch));
        if (check.Exit != 0)
            return Refuse(CodeApplyCodes.HunkMismatch, $"The patch does not apply to {baseCommit}: {FirstLine(check.Err)}", branch, baseCommit);

        // 5. Write: new branch at the base commit, apply to index and work tree, one commit. No checkout runs,
        // so no checkout hook could run either; every hook is disabled anyway through an empty hooks folder.
        // Once the first write starts it is not cancelled, so a rollback always follows a failure.
        cancellationToken.ThrowIfCancellationRequested();
        // Directories the patch may create, so a rollback can remove them again (and only them) when left empty.
        var missingDirs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
            for (var parent = Path.GetDirectoryName(Path.Combine(git.Root, path)); parent is not null &&
                 parent.Length > git.Root.Length && !Directory.Exists(parent); parent = Path.GetDirectoryName(parent))
                missingDirs.Add(parent);
        var write = CancellationToken.None;
        string? failure = null;
        if (git.Run(write, "branch", "--no-track", branch, baseCommit) is { Exit: not 0 } created)
            failure = $"git branch failed: {FirstLine(created.Err)}";
        else if (git.Run(write, "symbolic-ref", "HEAD", "refs/heads/" + branch) is { Exit: not 0 } switched)
            failure = $"switching HEAD failed: {FirstLine(switched.Err)}";
        else if (git.Run(write, "apply", "--index", git.PatchFile(patch)) is { Exit: not 0 } applied)
            failure = $"git apply failed: {FirstLine(applied.Err)}";
        else if (git.Run(write, "commit", "--no-verify", "--no-gpg-sign", "--quiet", "-m", message) is { Exit: not 0 } committed)
            failure = $"git commit failed: {FirstLine(committed.Err)}";
        else
        {
            var commit = git.Run(CancellationToken.None, "rev-parse", "--verify", "-q", "HEAD^{commit}").Out.Trim();
            var parent = git.Run(CancellationToken.None, "rev-parse", "--verify", "-q", "HEAD~1^{commit}").Out.Trim();
            if (commit.Length > 0 && parent == baseCommit)
                return new(true, CodeApplyCodes.Applied, $"Committed {commit} on new local branch '{branch}'; nothing was pushed.", branch, commit, baseCommit);
            failure = "the commit could not be verified as one new commit on the base commit.";
        }

        var restored = Rollback(git, originalRef, baseCommit, branch, paths, missingDirs);
        return Refuse(CodeApplyCodes.CommitFailed,
            $"{failure} The apply was rolled back{(restored ? "" : " INCOMPLETELY; check the repository")}.", branch, baseCommit);
    }

    // Puts HEAD back on the original branch, restores only the paths the patch names to the base commit (index and
    // work tree), removes files and directories the patch created, and deletes the new branch. Nothing outside the
    // patch's paths is touched: there is no repository-wide reset, so concurrent work elsewhere in the tree survives.
    static bool Rollback(Git git, string originalRef, string baseCommit, string branch,
        IReadOnlyList<string> paths, IReadOnlySet<string> missingDirs)
    {
        var none = CancellationToken.None;
        git.Run(none, "symbolic-ref", "HEAD", originalRef);
        if (PathsStatus(git, paths).Length > 0)
        {
            foreach (var path in paths)
            {
                if (git.Run(none, "cat-file", "-e", $"{baseCommit}:{path}").Exit == 0)
                    git.Run(none, "--literal-pathspecs", "checkout", "-q", baseCommit, "--", path);
                else
                {
                    git.Run(none, "--literal-pathspecs", "rm", "-q", "--cached", "--ignore-unmatch", "--", path);
                    var full = Path.Combine(git.Root, path);
                    try { if (File.Exists(full) || new FileInfo(full).LinkTarget is not null) File.Delete(full); }
                    catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
        }
        foreach (var directory in missingDirs.OrderByDescending(d => d.Length))
            try { if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory); }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
        if (git.Run(none, "show-ref", "--verify", "-q", "refs/heads/" + branch).Exit == 0)
            git.Run(none, "branch", "-D", "--", branch);
        return git.Run(none, "symbolic-ref", "-q", "HEAD").Out.Trim() == originalRef &&
               git.Run(none, "rev-parse", "--verify", "-q", originalRef).Out.Trim() == baseCommit &&
               git.Run(none, "show-ref", "--verify", "-q", "refs/heads/" + branch).Exit != 0 &&
               PathsStatus(git, paths).Length == 0;
    }

    // `git status` limited to the patch's paths, taken literally (no pathspec magic or globs).
    static string PathsStatus(Git git, IReadOnlyList<string> paths)
    {
        var result = git.Run(CancellationToken.None,
            ["--literal-pathspecs", "status", "--porcelain=v1", "--untracked-files=all", "--", .. paths]);
        return result.Exit == 0 ? result.Out : "status failed";
    }

    /// <summary>Null when <paramref name="branch"/> may be created, otherwise why not.</summary>
    public static string? BranchRefusal(string branch)
    {
        if (string.IsNullOrEmpty(branch) || !BranchShape.IsMatch(branch) || branch.Contains("..", StringComparison.Ordinal) ||
            branch.EndsWith(".lock", StringComparison.Ordinal) || branch.EndsWith('.'))
            return $"Branch '{branch}' is refused: Fieri.Code.Apply creates only new local branches named {BranchPrefix}<name> (letters, digits, '.', '_', '-').";
        return null;
    }

    static string GeneratedBranch(string patch) =>
        BranchPrefix + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + "-" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(patch)))[..8].ToLowerInvariant();

    /// <summary>
    /// The relative paths named by the patch's headers (diff --git, ---/+++, rename/copy from/to), with the a/ and b/
    /// prefixes removed. Sets <paramref name="refusal"/> for an absolute or quoted path or a symlink mode.
    /// </summary>
    public static IReadOnlyList<string> PatchPaths(string patch, out (string Code, string Message)? refusal)
    {
        refusal = null;
        var paths = new List<string>();
        foreach (var raw in patch.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            string[] found;
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                var rest = line["diff --git ".Length..];
                var split = rest.IndexOf(" b/", StringComparison.Ordinal);
                found = rest.StartsWith('"') || split < 0 ? [rest] : [rest[..split], rest[(split + 1)..]];
                found = found.Select(StripPrefix).ToArray();
            }
            else if (line.StartsWith("--- ", StringComparison.Ordinal) || line.StartsWith("+++ ", StringComparison.Ordinal))
            {
                var name = line[4..];
                var tab = name.IndexOf('\t');
                if (tab >= 0) name = name[..tab];
                if (name == "/dev/null") continue;
                found = [StripPrefix(name)];
            }
            else if (FirstPrefix(line, "rename from ", "rename to ", "copy from ", "copy to ") is { } header)
                found = [line[header.Length..]];
            else
            {
                if (Regex.IsMatch(line, @"^(new file mode|deleted file mode|old mode|new mode) 120000\s*$") ||
                    Regex.IsMatch(line, @"^index [0-9a-fA-F]+\.\.[0-9a-fA-F]+ 120000\s*$"))
                {
                    refusal = (CodeApplyCodes.PathSymlink, "The patch creates, changes or deletes a symbolic link; Fieri.Code.Apply refuses symlinks.");
                    return paths;
                }
                continue;
            }
            foreach (var path in found)
            {
                if (path.StartsWith('"'))
                {
                    refusal = (CodeApplyCodes.PathInvalid, $"The patch names a quoted path ({path}); only plain paths are accepted.");
                    return paths;
                }
                if (IsAbsolute(path))
                {
                    refusal = (CodeApplyCodes.PathAbsolute, $"The patch names the absolute path '{path}'.");
                    return paths;
                }
                if (!paths.Contains(path, StringComparer.Ordinal)) paths.Add(path);
            }
        }
        return paths;

        static string StripPrefix(string p) => p.StartsWith("a/", StringComparison.Ordinal) || p.StartsWith("b/", StringComparison.Ordinal) ? p[2..] : p;
        static string? FirstPrefix(string l, params string[] prefixes) => prefixes.FirstOrDefault(p => l.StartsWith(p, StringComparison.Ordinal));
    }

    static bool IsAbsolute(string path) =>
        path.StartsWith('/') || path.StartsWith('\\') || Path.IsPathRooted(path) || Regex.IsMatch(path, "^[A-Za-z]:");

    /// <summary>Null when <paramref name="path"/> (relative to <paramref name="root"/>) may be written, otherwise the refusal.</summary>
    public static (string Code, string Message)? PathRefusal(string root, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0'))
            return (CodeApplyCodes.PathInvalid, "The patch names an empty path.");
        if (IsAbsolute(path))
            return (CodeApplyCodes.PathAbsolute, $"The patch names the absolute path '{path}'.");
        var segments = path.Split('/', '\\');
        if (segments.Any(s => s == ".."))
            return (CodeApplyCodes.PathParent, $"The patch path '{path}' contains '..'.");
        if (segments.Any(s => s.TrimEnd('.', ' ').Equals(".git", StringComparison.OrdinalIgnoreCase)))
            return (CodeApplyCodes.PathGit, $"The patch path '{path}' is inside .git.");
        if (segments.Any(s => s.Length == 0 || s == "."))
            return (CodeApplyCodes.PathInvalid, $"The patch path '{path}' has an empty or '.' segment.");
        var current = root;
        foreach (var segment in segments)
        {
            current = Path.Combine(current, segment);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.Exists || info.LinkTarget is not null)
            {
                if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return (CodeApplyCodes.PathSymlink, $"The patch path '{path}' is or passes through the symbolic link '{Path.GetRelativePath(root, current)}'.");
            }
            else break; // Nothing below a missing component exists yet.
        }
        return null;
    }

    // `git apply --numstat -z`: "added\tdeleted\tpath\0", or "added\tdeleted\t\0old\0new\0" for a rename or copy.
    static IEnumerable<string> NumstatPaths(string output)
    {
        var tokens = output.Split('\0');
        for (var i = 0; i < tokens.Length; i++)
        {
            var parts = tokens[i].Split('\t');
            if (parts.Length < 3) continue;
            if (parts[2].Length > 0) { yield return parts[2]; continue; }
            if (i + 1 < tokens.Length) yield return tokens[++i];
            if (i + 1 < tokens.Length) yield return tokens[++i];
        }
    }

    static string FirstLine(string text)
    {
        var line = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "(no output)";
        return line.Length > 300 ? line[..300] : line;
    }

    // Runs git with an argument list (no shell), no hooks, no fsmonitor, no prompts and no inherited repository variables.
    sealed class Git : IDisposable
    {
        readonly string hooks = Directory.CreateTempSubdirectory("fieri-nohooks-").FullName;
        string? patchFile;
        public string Root { get; private set; }

        public Git(string directory) => Root = Path.GetFullPath(directory);

        public void UseRoot(string root) => Root = Path.GetFullPath(root);

        // The patch is written outside the repository so it never shows up as an untracked file.
        public string PatchFile(string patch)
        {
            if (patchFile is null)
            {
                patchFile = Path.Combine(hooks + "-patch");
                File.WriteAllText(patchFile, patch.EndsWith('\n') ? patch : patch + "\n", new UTF8Encoding(false));
            }
            return patchFile;
        }

        public (int Exit, string Out, string Err) Run(CancellationToken cancellationToken, params string[] args)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = Root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
            };
            foreach (var a in new[] { "-c", "core.hooksPath=" + hooks, "-c", "core.fsmonitor=false", "-c", "commit.gpgSign=false", "-c", "core.quotePath=false" })
                start.ArgumentList.Add(a);
            foreach (var a in args) start.ArgumentList.Add(a);
            foreach (var name in start.Environment.Keys.ToArray())
                if (name.StartsWith("GIT_", StringComparison.Ordinal) && !name.StartsWith("GIT_AUTHOR_", StringComparison.Ordinal) &&
                    !name.StartsWith("GIT_COMMITTER_", StringComparison.Ordinal))
                    start.Environment.Remove(name);
            start.Environment["GIT_TERMINAL_PROMPT"] = "0";
            start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
            start.Environment["LC_ALL"] = "C";
            using var process = Process.Start(start) ?? throw new InvalidOperationException("git could not be started.");
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            if (!process.WaitForExit(GitTimeout))
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                process.WaitForExit();
                return (-1, stdout.Result, "git timed out.");
            }
            return (process.ExitCode, stdout.Result, stderr.Result);
        }

        public void Dispose()
        {
            try { Directory.Delete(hooks, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            try { if (patchFile is not null) File.Delete(patchFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}

/// <summary>
/// T-FIE-34: registers Fieri.Code.Apply (Write effect) on a registry, and the policy check the CLI and the MCP server
/// run before any step of a plan that uses it.
/// </summary>
public static class CodeApplyCapability
{
    public const string Name = "Fieri.Code.Apply";
    public const string Version = "1.0";

    /// <summary>patch (unified diff), branch ("" = generated agent/change-*), commit message, push (must be false).</summary>
    public static readonly ObjectSchema InputSchema = new(
        new SchemaField("patch", SchemaType.String), new SchemaField("branch", SchemaType.String),
        new SchemaField("message", SchemaType.String), new SchemaField("push", SchemaType.Boolean));

    public static readonly ObjectSchema OutputSchema = new(
        new SchemaField("applied", SchemaType.Boolean), new SchemaField("code", SchemaType.String),
        new SchemaField("message", SchemaType.String), new SchemaField("branch", SchemaType.String),
        new SchemaField("commit", SchemaType.String), new SchemaField("baseCommit", SchemaType.String),
        new SchemaField("pushed", SchemaType.Boolean));

    /// <summary>Registers Fieri.Code.Apply on <paramref name="registry"/>, applying patches in the repository at <paramref name="repository"/>.</summary>
    public static CapabilityDescriptor Register(CapabilityRegistry registry, string repository)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(repository);
        var root = Path.GetFullPath(repository);
        return registry.Register(Name, InputSchema, OutputSchema, CapabilityEffect.Write, (input, token) =>
        {
            var request = new CodeApplyRequest(
                input.GetProperty("patch").GetString()!, input.GetProperty("branch").GetString()!,
                input.GetProperty("message").GetString()!, input.GetProperty("push").GetBoolean());
            var result = CodeApply.Apply(root, request, token);
            var output = ToJson(result);
            if (!result.Applied) throw new CapabilityFailureException(output, $"[{result.Code}] {result.Message}");
            return ValueTask.FromResult(output);
        }, version: Version);
    }

    public static JsonElement ToJson(CodeApplyResult result) => JsonSerializer.SerializeToElement(new Dictionary<string, object>
    {
        ["applied"] = result.Applied,
        ["code"] = result.Code,
        ["message"] = result.Message,
        ["branch"] = result.Branch ?? "",
        ["commit"] = result.Commit ?? "",
        ["baseCommit"] = result.BaseCommit ?? "",
        ["pushed"] = result.Pushed,
    });

    /// <summary>
    /// Null when every Fieri.Code.Apply step of <paramref name="plan"/> is granted the Write effect, otherwise the refusal.
    /// The Write effect is granted only by a policy that lists Fieri.Code.Apply in allowedCapabilities and whose write
    /// roots contain (or are) <paramref name="repository"/>. With no policy it is never granted.
    /// </summary>
    public static string? PolicyRefusal(Plan plan, string repository, RunPolicy? policy)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(repository);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repository));
        foreach (var step in plan.Steps ?? [])
        {
            if (step is null || step.Capability != Name) continue;
            if (policy is null)
                return $"[write-not-granted] step '{step.Id}' ({Name}) has the Write effect and needs a --policy that grants it; there is no policy.";
            if (!policy.AllowedCapabilities.Contains(Name, StringComparer.Ordinal))
                return $"[write-not-granted] step '{step.Id}' ({Name}) is not in the --policy allowedCapabilities [{string.Join(", ", policy.AllowedCapabilities)}].";
            var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!policy.WriteRoots.Any(r => string.Equals(Path.TrimEndingDirectorySeparator(r), root, comparison) || EffectRights.IsInside(r, root)))
                return $"[write-not-granted] step '{step.Id}' ({Name}) writes the repository '{root}', which is not under any --policy write root [{string.Join(", ", policy.WriteRoots)}].";
        }
        return null;
    }
}
