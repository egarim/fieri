using System.Text;
using System.Text.Json.Nodes;
using Fieri.Compiler;
using Fieri.Core;
using Xunit;

// T-FIE-39: the opt-in ScriptSkillRunner. Every test uses a counting process starter in place of bwrap, so
// the checks, the refusals and the bwrap argument list are shown without starting a real sandbox. Nothing
// here runs the skill; the real bwrap sandbox is not exercised by these tests (R-SEC1). T-FIE-64: the
// fixture writes POSIX '#!/bin/sh' stand-ins for a Linux host, so every test here is [UnixFact].
public sealed class ScriptSkillExecutionTests : IDisposable
{
    sealed class CountingStarter : IScriptSkillProcessStarter
    {
        public int Calls;
        public string? FileName;
        public IReadOnlyList<string>? Arguments;
        public string? Input;
        public bool DllExisted;

        public Task<ScriptSkillProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string standardInput, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls++;
            FileName = fileName;
            Arguments = arguments;
            Input = standardInput;
            DllExisted = File.Exists(arguments[^1]);
            return Task.FromResult(new ScriptSkillProcessResult(0, "5", "", false));
        }
    }

    readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("fieri-t-fie-39-");
    readonly SigningKey reviewer;
    readonly SigningKey stranger;
    readonly TrustedKeys anchor;
    readonly string toolDirectory;
    readonly string workRoot;

    public ScriptSkillExecutionTests()
    {
        reviewer = SkillStoreTests.Key(dir.FullName, "reviewer.key");
        stranger = SkillStoreTests.Key(dir.FullName, "stranger.key");
        anchor = TrustedKeys.Create([new TrustedKey("bea", reviewer.PublicKey, "Bea", TrustedKeyRole.Reviewer)]);
        toolDirectory = Directory.CreateDirectory(Path.Combine(dir.FullName, "path")).FullName;
        WriteExecutable(Path.Combine(toolDirectory, BwrapSandbox.BwrapName));
        WriteExecutable(Path.Combine(toolDirectory, "dotnet"));
        workRoot = Directory.CreateDirectory(Path.Combine(dir.FullName, "work")).FullName;
    }

    public void Dispose()
    {
        reviewer.Dispose();
        stranger.Dispose();
        try { dir.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    static void WriteExecutable(string path)
    {
        File.WriteAllText(path, "#!/bin/sh\nexit 99\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    static ScriptSkill Skill() => new(
        "add",
        "Ana",
        """
        var input = JsonNode.Parse(Console.In.ReadToEnd())!.AsObject();
        Console.Write((int)input["a"]! + (int)input["b"]!);
        """,
        JsonNode.Parse("""
        {"type":"object","properties":{"a":{"type":"integer"},"b":{"type":"integer"},"label":{"type":"string"}},"required":["a","b"],"additionalProperties":false}
        """)!.AsObject());

    static JsonNode Input(string json) => JsonNode.Parse(json)!;

    static readonly JsonNode GoodInput = Input("""{"a":2,"b":3}""");

    /// <summary>A Linux host whose PATH holds stand-in bwrap and dotnet files (never run).</summary>
    BwrapSandbox Sandbox(bool linux = true, bool withBwrap = true) => new(
        environment: name => name == "PATH" ? (withBwrap ? toolDirectory : Path.Combine(dir.FullName, "empty")) : null,
        isLinux: () => linux);

    ScriptSkillOptions Enabled(TrustedKeys? trustAnchor) => new()
    {
        Enabled = true,
        TrustAnchor = trustAnchor,
        WorkRoot = workRoot,
        PrlimitPath = "/usr/bin/prlimit",
        DotnetPath = Path.Combine(toolDirectory, "dotnet"),
    };

    static string LoadedSkillAssemblies() => string.Join(",", AppDomain.CurrentDomain.GetAssemblies()
        .Select(a => a.GetName().Name ?? "")
        .Where(n => n.StartsWith("fieri-skill-", StringComparison.Ordinal)));

    // ---- acceptance criteria ----

    [UnixFact]
    public async Task OffByDefaultStartsNothing()
    {
        var skill = Skill();
        var starter = new CountingStarter();
        var runner = new ScriptSkillRunner(sandbox: Sandbox(), starter: starter);

        Assert.False(runner.Options.Enabled);
        var result = await runner.RunAsync(skill, ScriptSkillApproval.Sign(skill, reviewer), GoodInput);

        Assert.True(result.Refused);
        Assert.Equal(ScriptSkillOutcome.Disabled, result.Outcome);
        Assert.Equal(0, runner.ProcessStarts);
        Assert.Equal(0, starter.Calls);
        Assert.Empty(Directory.GetFileSystemEntries(workRoot));

        // The same skill, approval and input run once the runner is enabled: only the switch refused it.
        var enabled = new ScriptSkillRunner(Enabled(anchor), Sandbox(), starter);
        Assert.Equal(ScriptSkillOutcome.Ran, (await enabled.RunAsync(skill, ScriptSkillApproval.Sign(skill, reviewer), GoodInput)).Outcome);
    }

    [UnixFact]
    public async Task NoTrustAnchorRefused()
    {
        var skill = Skill();
        var starter = new CountingStarter();
        var runner = new ScriptSkillRunner(Enabled(trustAnchor: null), Sandbox(), starter);

        var result = await runner.RunAsync(skill, ScriptSkillApproval.Sign(skill, reviewer), GoodInput);

        Assert.True(result.Refused);
        Assert.Equal(ScriptSkillOutcome.NoTrustAnchor, result.Outcome);
        Assert.Contains("trust anchor", result.Reason);
        Assert.Equal(0, runner.ProcessStarts);
        Assert.Equal(0, starter.Calls);
        Assert.Empty(Directory.GetFileSystemEntries(workRoot));
    }

    [UnixFact]
    public async Task TamperedRecordRefused()
    {
        var skill = Skill();
        var starter = new CountingStarter();
        var runner = new ScriptSkillRunner(Enabled(anchor), Sandbox(), starter);
        var record = ScriptSkillApproval.Sign(skill, reviewer);

        // Every single-byte change of the record, anywhere in it, is refused before anything runs.
        var bytes = Encoding.UTF8.GetBytes(record);
        for (var i = 0; i < bytes.Length; i++)
        {
            var altered = (byte[])bytes.Clone();
            altered[i] ^= 0x01;
            var result = await runner.RunAsync(skill, Encoding.UTF8.GetString(altered), GoodInput);
            Assert.True(result.Refused, $"byte {i} altered was accepted");
            Assert.Equal(ScriptSkillOutcome.VerificationFailed, result.Outcome);
        }

        // A record signed by a key that is not in the anchor is refused too.
        var foreign = await runner.RunAsync(skill, ScriptSkillApproval.Sign(skill, stranger), GoodInput);
        Assert.Equal(ScriptSkillOutcome.VerificationFailed, foreign.Outcome);
        Assert.Contains("not in the trust anchor", foreign.Reason);

        // So is a key that is listed but only as a runner, and a reviewer who is also the skill's author.
        var runnerOnly = TrustedKeys.Create([new TrustedKey("bea", reviewer.PublicKey, "Bea", TrustedKeyRole.Runner)]);
        var notReviewer = await new ScriptSkillRunner(Enabled(runnerOnly), Sandbox(), starter).RunAsync(skill, record, GoodInput);
        Assert.Equal(ScriptSkillOutcome.VerificationFailed, notReviewer.Outcome);
        var selfApproved = await runner.RunAsync(skill with { Author = "Bea" }, ScriptSkillApproval.Sign(skill with { Author = "Bea" }, reviewer), GoodInput);
        Assert.Equal(ScriptSkillOutcome.VerificationFailed, selfApproved.Outcome);

        // A valid record does not approve a changed source.
        var changed = await runner.RunAsync(skill with { Source = skill.Source + "\n// changed" }, record, GoodInput);
        Assert.Equal(ScriptSkillOutcome.VerificationFailed, changed.Outcome);

        Assert.Equal(0, runner.ProcessStarts);
        Assert.Equal(0, starter.Calls);

        // The untouched record passes verification.
        Assert.Equal(ScriptSkillOutcome.Ran, (await runner.RunAsync(skill, record, GoodInput)).Outcome);
        Assert.Equal(1, starter.Calls);
    }

    [UnixFact]
    public async Task InputSchemaMismatchRefused()
    {
        var skill = Skill();
        var starter = new CountingStarter();
        var runner = new ScriptSkillRunner(Enabled(anchor), Sandbox(), starter);
        var record = ScriptSkillApproval.Sign(skill, reviewer);

        var missing = await runner.RunAsync(skill, record, Input("""{"a":2}"""));
        Assert.Equal(ScriptSkillOutcome.InputRejected, missing.Outcome);
        Assert.Contains("'b'", missing.Reason);

        var wrongType = await runner.RunAsync(skill, record, Input("""{"a":"2","b":3}"""));
        Assert.Equal(ScriptSkillOutcome.InputRejected, wrongType.Outcome);
        Assert.Contains("$.a", wrongType.Reason);

        var notInteger = await runner.RunAsync(skill, record, Input("""{"a":2.5,"b":3}"""));
        Assert.Equal(ScriptSkillOutcome.InputRejected, notInteger.Outcome);

        var extra = await runner.RunAsync(skill, record, Input("""{"a":2,"b":3,"x":true}"""));
        Assert.Equal(ScriptSkillOutcome.InputRejected, extra.Outcome);

        Assert.Equal(0, runner.ProcessStarts);
        Assert.Equal(0, starter.Calls);

        // Matching input passes the check and reaches the sandbox, receiving the input as canonical JSON.
        var matching = await runner.RunAsync(skill, record, Input("""{"b":3,"label":"sum","a":2}"""));
        Assert.Equal(ScriptSkillOutcome.Ran, matching.Outcome);
        Assert.Equal(1, starter.Calls);
        Assert.Equal("""{"a":2,"b":3,"label":"sum"}""", starter.Input);
        Assert.Null(ScriptSkillInputSchema.Check(GoodInput, skill.InputSchema));
    }

    [UnixFact]
    public async Task NonLinuxRefusedNoFallback()
    {
        var skill = Skill();
        var record = ScriptSkillApproval.Sign(skill, reviewer);

        var starter = new CountingStarter();
        var notLinux = new ScriptSkillRunner(Enabled(anchor), Sandbox(linux: false), starter);
        var refused = await notLinux.RunAsync(skill, record, GoodInput);
        Assert.Equal(ScriptSkillOutcome.SandboxUnavailable, refused.Outcome);
        Assert.Contains("no unsandboxed fallback", refused.Reason);
        Assert.Equal(0, notLinux.ProcessStarts);

        var noBwrap = new ScriptSkillRunner(Enabled(anchor), Sandbox(withBwrap: false), starter);
        var missing = await noBwrap.RunAsync(skill, record, GoodInput);
        Assert.Equal(ScriptSkillOutcome.SandboxUnavailable, missing.Outcome);
        Assert.Contains("bwrap was not found", missing.Reason);
        Assert.Equal(0, noBwrap.ProcessStarts);

        Assert.Equal(0, starter.Calls);
        Assert.Empty(Directory.GetFileSystemEntries(workRoot));
    }

    [UnixFact]
    public async Task SandboxArgsDenyNetwork()
    {
        var policy = WorkerPolicy.Build(workRoot);
        var dll = Path.Combine(workRoot, "fieri-skill-0123456789abcdef.dll");
        var built = ScriptSkillRunner.SandboxArguments(policy, "/usr/bin/prlimit", "/usr/bin/dotnet", dll);
        AssertDeniesNetwork(built);
        Assert.Equal(dll, built[^1]);

        // The list the runner hands to the process starter is the same shape: bwrap with the network unshared.
        var skill = Skill();
        var starter = new CountingStarter();
        var runner = new ScriptSkillRunner(Enabled(anchor), Sandbox(), starter);
        Assert.Equal(ScriptSkillOutcome.Ran, (await runner.RunAsync(skill, ScriptSkillApproval.Sign(skill, reviewer), GoodInput)).Outcome);
        Assert.Equal(Path.Combine(toolDirectory, BwrapSandbox.BwrapName), starter.FileName);
        AssertDeniesNetwork(starter.Arguments!);

        static void AssertDeniesNetwork(IReadOnlyList<string> argv)
        {
            var options = argv.Take(argv.ToList().IndexOf("--")).ToList();
            Assert.Contains("--unshare-net", options);
            Assert.DoesNotContain("--share-net", argv);
            Assert.DoesNotContain(argv, a => a.Contains("share-net", StringComparison.Ordinal) && a != "--unshare-net");
        }
    }

    [UnixFact]
    public async Task NoScriptAssemblyInHost()
    {
        var skill = Skill();
        var record = ScriptSkillApproval.Sign(skill, reviewer);
        var starter = new CountingStarter();

        // A run that compiles the skill: the DLL is written for the sandbox, never loaded here.
        var runner = new ScriptSkillRunner(Enabled(anchor), Sandbox(), starter);
        var ran = await runner.RunAsync(skill, record, GoodInput);
        Assert.Equal(ScriptSkillOutcome.Ran, ran.Outcome);
        Assert.True(starter.DllExisted, "the skill DLL should have been emitted for the sandbox");
        Assert.EndsWith(skill.AssemblyName + ".dll", starter.Arguments![^1]);

        // A refused run.
        var refused = await new ScriptSkillRunner(sandbox: Sandbox(), starter: starter).RunAsync(skill, record, GoodInput);
        Assert.True(refused.Refused);

        Assert.DoesNotContain(AppDomain.CurrentDomain.GetAssemblies(), a => a.GetName().Name == skill.AssemblyName);
        Assert.Equal("", LoadedSkillAssemblies());
        // The per-run directory (with the DLL) is removed after the run.
        Assert.Empty(Directory.GetFileSystemEntries(workRoot));
    }

    // ---- supporting checks ----

    [UnixFact]
    public async Task UncompilableSkillIsRefusedAndStartsNothing()
    {
        var skill = Skill() with { Source = "this is not C#" };
        var starter = new CountingStarter();
        var runner = new ScriptSkillRunner(Enabled(anchor), Sandbox(), starter);
        var result = await runner.RunAsync(skill, ScriptSkillApproval.Sign(skill, reviewer), GoodInput);
        Assert.Equal(ScriptSkillOutcome.CompileFailed, result.Outcome);
        Assert.Equal(0, starter.Calls);
    }

    [UnixFact]
    public void UnsupportedSchemaKeywordFailsClosed()
    {
        var schema = JsonNode.Parse("""{"type":"object","properties":{"a":{"type":"string","pattern":"^x"}}}""")!.AsObject();
        Assert.Contains("unsupported keyword 'pattern'", ScriptSkillInputSchema.Check(Input("""{"a":"x"}"""), schema));
    }
}
