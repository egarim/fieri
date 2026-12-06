using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fieri.Core;
using Fieri.Mcp;
using Xunit;
using Cli = Fieri.Cli.Program;

// T-FIE-33: `fieri run` and the MCP run_plan tool take the folder Fieri starts in as the PlanExecutor's WorkTree, only
// when the policy lists exactly that folder in "trustedRepositories". An untrusted start folder, or no policy, is refused
// before any step runs. The passing runs start the real npm and node on tests/Fixtures/NodeRepo, offline, with no install;
// the build computers have node and npm, so a missing tool fails these tests loudly instead of skipping them.
public sealed class WorkTreeRunTests : IDisposable
{
    readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("fieri-worktree-");
    public void Dispose() => dir.Delete(recursive: true);

    static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "Fieri.slnx"))) return d.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    static string NodeRepo() => Path.Combine(RepoRoot(), "tests", "Fixtures", "NodeRepo");

    // The two-step plan of the acceptance criteria: npm test, then node --test on the fixture's test file.
    const string TwoStepPlan = """
        {
          "steps": [
            { "id": "npm-test", "capability": "Fieri.Process.Run", "arguments": { "command": "npm", "argv": ["test"] } },
            { "id": "node-test", "capability": "Fieri.Process.Run", "arguments": { "command": "node", "argv": ["--test", "test/sum.test.js"] } }
          ]
        }
        """;

    // Counts every start, so a refused plan can be shown to start nothing.
    sealed class CountingRunner : IProcessRunner
    {
        public int Calls;
        public Task<ProcessRunResult> RunAsync(ProcessInvocation invocation, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new ProcessRunResult(0, null, null, "ok 1 - counted\n1..1\n"));
        }
    }

    static void RequireTool(string name)
    {
        var names = OperatingSystem.IsWindows() ? new[] { name + ".cmd", name + ".exe", name } : [name];
        var found = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(folder => names.Any(n => File.Exists(Path.Combine(folder, n))));
        Assert.True(found, $"'{name}' was not found on PATH. The T-FIE-33 work-tree tests run the real npm and node and must not be skipped; install Node.js on this computer.");
    }

    string PolicyJson(params string[] trusted) => new JsonObject
    {
        ["allowedCapabilities"] = new JsonArray("Fieri.Process.Run"),
        ["writeRoots"] = new JsonArray(dir.FullName),
        ["network"] = false,
        ["trustedRepositories"] = new JsonArray(trusted.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
    }.ToJsonString();

    string WriteFile(string name, string content)
    {
        var path = Path.Combine(dir.FullName, name);
        File.WriteAllText(path, content);
        return path;
    }

    sealed record CliResult(int Exit, JsonObject? Manifest, string Out, string Err);

    // Runs `fieri run <plan> [--policy <policy>]` with the CLI started in startFolder. Real runners unless counting ones are given.
    async Task<CliResult> RunCli(string startFolder, string? policyJson, CountingRunner? counting = null)
    {
        var plan = WriteFile("plan.json", TwoStepPlan);
        var args = new List<string> { "run", plan };
        if (policyJson is not null) args.AddRange(["--policy", WriteFile("policy.json", policyJson)]);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = counting is null
            ? await Cli.RunAsync(args.ToArray(), stdout, stderr, startFolder)
            : await Cli.RunAsync(args.ToArray(), stdout, stderr, startFolder, counting, counting);
        var text = stdout.ToString();
        var manifest = text.TrimStart().StartsWith('{') ? JsonNode.Parse(text)!.AsObject() : null;
        return new(exit, manifest, text, stderr.ToString());
    }

    sealed record McpResult(bool IsError, JsonObject Body);

    // Sends one run_plan call to an in-process MCP server started in startFolder and returns its tool result.
    static async Task<McpResult> RunMcp(RunPolicy? policy, string startFolder, string planJson, IProcessRunner? testRunner = null)
    {
        var call = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "run_plan", ["arguments"] = JsonNode.Parse(planJson) },
        };
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(call.ToJsonString() + "\n"));
        using var output = new MemoryStream();
        var log = new StringWriter();
        await new McpServer(policy, startFolder, log, testRunner).RunAsync(input, output);
        var lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var response = Assert.Single(lines);
        var result = JsonNode.Parse(response)!["result"]!.AsObject();
        var text = (string)result["content"]![0]!["text"]!;
        return new((bool)result["isError"]!, JsonNode.Parse(text)!.AsObject());
    }

    RunPolicy Policy(params string[] trusted) => RunPolicy.Parse(PolicyJson(trusted), dir.FullName);

    static void AssertCompletedBothPassed(JsonObject manifest, string context)
    {
        Assert.True((string?)manifest["status"] == "Completed", $"{context}: expected Completed, got {manifest.ToJsonString()}");
        Assert.True((bool)manifest["succeeded"]!);
        var steps = manifest["steps"]!.AsArray();
        Assert.Equal(["npm-test", "node-test"], steps.Select(s => (string)s!["name"]!));
        foreach (var step in steps)
        {
            Assert.Equal("passed", (string?)step!["result"]);
            Assert.Equal(0, (int?)step["exitCode"]);
            Assert.Equal(2, (int?)step["testCount"]);
        }
    }

    static void AssertRefusedNothingRan(JsonObject manifest)
    {
        Assert.Equal("Refused", (string?)manifest["status"]);
        Assert.False((bool)manifest["succeeded"]!);
        Assert.Contains("Refused", (string?)manifest["error"]);
        Assert.Contains("[untrusted-repository]", (string?)manifest["error"]);
        foreach (var step in manifest["steps"]!.AsArray())
        {
            Assert.NotEqual("passed", (string?)step!["result"]);
            Assert.Equal(EvidenceManifest.NotRun, (string?)step["result"]);
        }
    }

    // AC1
    [Fact]
    public async Task CliRunsNodeTestsInTrustedFolder()
    {
        RequireTool("node");
        RequireTool("npm");
        var result = await RunCli(NodeRepo(), PolicyJson(NodeRepo()));
        Assert.True(result.Exit == 0, $"exit {result.Exit}\nstdout:\n{result.Out}\nstderr:\n{result.Err}");
        AssertCompletedBothPassed(result.Manifest!, "fieri run");
    }

    // AC2
    [Fact]
    public async Task McpRunPlanRunsNodeTestsInTrustedFolder()
    {
        RequireTool("node");
        RequireTool("npm");
        var result = await RunMcp(Policy(NodeRepo()), NodeRepo(), TwoStepPlan);
        Assert.False(result.IsError, result.Body.ToJsonString());
        AssertCompletedBothPassed(result.Body, "run_plan");
    }

    // AC3
    [Fact]
    public async Task CliRefusesUntrustedFolder()
    {
        var counting = new CountingRunner();
        // The policy trusts another folder, not the start folder.
        var result = await RunCli(NodeRepo(), PolicyJson(dir.FullName), counting);
        Assert.NotEqual(0, result.Exit);
        Assert.NotNull(result.Manifest);
        AssertRefusedNothingRan(result.Manifest!);
        Assert.Contains("not listed", (string?)result.Manifest!["error"]);
        Assert.Equal(0, counting.Calls);
    }

    // AC4
    [Fact]
    public async Task McpRefusesUntrustedFolder()
    {
        var counting = new CountingRunner();
        var result = await RunMcp(Policy(dir.FullName), NodeRepo(), TwoStepPlan, counting);
        Assert.True(result.IsError);
        AssertRefusedNothingRan(result.Body);
        Assert.Equal(0, counting.Calls);
    }

    // AC5
    [Fact]
    public async Task RunWithoutPolicyIsRefused()
    {
        // fieri run with no --policy.
        var counting = new CountingRunner();
        var cli = await RunCli(NodeRepo(), null, counting);
        Assert.NotEqual(0, cli.Exit);
        AssertRefusedNothingRan(cli.Manifest!);
        Assert.Contains("no policy", (string?)cli.Manifest!["error"]);
        Assert.Equal(0, counting.Calls);

        // fieri run --policy naming a policy file that is not present.
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var missing = Path.Combine(dir.FullName, "absent-policy.json");
        var exit = await Cli.RunAsync(["run", WriteFile("plan.json", TwoStepPlan), "--policy", missing], stdout, stderr, NodeRepo(), counting, counting);
        Assert.NotEqual(0, exit);
        Assert.DoesNotContain("passed", stdout.ToString());
        Assert.Equal(0, counting.Calls);

        // run_plan on a server that has no policy.
        var mcp = await RunMcp(null, NodeRepo(), TwoStepPlan, counting);
        Assert.True(mcp.IsError);
        AssertRefusedNothingRan(mcp.Body);
        Assert.Equal(0, counting.Calls);

        // An echo plan is refused too: a server without a policy runs nothing.
        var echo = await RunMcp(null, NodeRepo(), """{"steps":[{"id":"one","capability":"echo","arguments":{"message":"hi"}}]}""", counting);
        Assert.True(echo.IsError);
        Assert.Equal("Refused", (string?)echo.Body["status"]);
        Assert.Equal(EvidenceManifest.NotRun, (string?)echo.Body["steps"]![0]!["result"]);

        // The MCP host refuses to start serving when the policy file is not present.
        Assert.NotEqual(0, await Fieri.Mcp.Program.Main(["--policy", missing]));
    }

    // AC6
    [Fact]
    public async Task TrustMatchesOnlyExactFolder()
    {
        var repo = NodeRepo();
        var sub = Path.Combine(repo, "test");
        var parent = Path.GetDirectoryName(repo)!;

        // Subfolder and parent of the trusted entry are refused, through the CLI and MCP, and nothing starts.
        foreach (var start in new[] { sub, parent })
        {
            var counting = new CountingRunner();
            var cli = await RunCli(start, PolicyJson(repo), counting);
            Assert.NotEqual(0, cli.Exit);
            AssertRefusedNothingRan(cli.Manifest!);
            var mcp = await RunMcp(Policy(repo), start, TwoStepPlan, counting);
            Assert.True(mcp.IsError);
            AssertRefusedNothingRan(mcp.Body);
            Assert.Equal(0, counting.Calls);
            Assert.Null(StartFolderTrust.TrustedWorkTree(start, Policy(repo)));
        }

        // A trusted subfolder does not make its parent trusted either.
        Assert.Null(StartFolderTrust.TrustedWorkTree(repo, Policy(sub)));
        Assert.Null(StartFolderTrust.TrustedWorkTree(repo, Policy(parent)));

        // The exact entry is accepted after full-path normalization: a trailing separator on the entry and a
        // start folder spelled through "test/.." both normalize to the same folder.
        var spelled = Path.Combine(repo, "test", "..");
        var entry = repo + Path.DirectorySeparatorChar;
        Assert.Equal(StartFolderTrust.Normalize(repo), StartFolderTrust.TrustedWorkTree(spelled, Policy(entry)));

        var accepted = new CountingRunner();
        var acceptedCli = await RunCli(spelled, PolicyJson(entry), accepted);
        Assert.True(acceptedCli.Exit == 0, $"exit {acceptedCli.Exit}\nstdout:\n{acceptedCli.Out}\nstderr:\n{acceptedCli.Err}");
        Assert.Equal("Completed", (string?)acceptedCli.Manifest!["status"]);
        var acceptedMcp = await RunMcp(Policy(entry), spelled, TwoStepPlan, accepted);
        Assert.False(acceptedMcp.IsError, acceptedMcp.Body.ToJsonString());
        Assert.Equal("Completed", (string?)acceptedMcp.Body["status"]);
        // Both steps of both runs started, in the trusted folder.
        Assert.Equal(4, accepted.Calls);

        // And the real runners pass there too.
        RequireTool("node");
        RequireTool("npm");
        var real = await RunCli(spelled, PolicyJson(entry));
        Assert.True(real.Exit == 0, $"exit {real.Exit}\nstdout:\n{real.Out}\nstderr:\n{real.Err}");
        AssertCompletedBothPassed(real.Manifest!, "fieri run from an equivalent spelling");
    }
}
