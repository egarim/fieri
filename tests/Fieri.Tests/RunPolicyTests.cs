using Xunit;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fieri.Cli;
using Fieri.Core;

// T-FIE-12: fieri run --policy <file>. The caller's policy limits capabilities, write roots and network
// before any step runs; the plan's own rights can only narrow it. Without --policy nothing changes.
public sealed class RunPolicyTests : IDisposable
{
    readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("fieri-policy-");
    public void Dispose() => dir.Delete(recursive: true);

    static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "Fieri.slnx"))) return d.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    // Counts process starts and reports success, so a step that does run is visible.
    sealed class CountingRunner : IProcessRunner
    {
        public int Calls;
        public Task<ProcessRunResult> RunAsync(ProcessInvocation invocation, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new ProcessRunResult(0));
        }
    }

    sealed record Result(int Exit, string Out, string Err, int ProcessCalls);

    static async Task<Result> Cli(string workingDirectory, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var runner = new CountingRunner();
        var exit = await Program.RunAsync(args, stdout, stderr, workingDirectory, runner);
        return new(exit, stdout.ToString(), stderr.ToString(), runner.Calls);
    }

    string Write(string relative, string content)
    {
        var path = Path.Combine(dir.FullName, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return relative;
    }

    Task<Result> RunWithPolicy(string planJson, string policyJson)
    {
        Write("plans/plan.json", planJson);
        Write("policy.json", policyJson);
        return Cli(dir.FullName, "run", "plans/plan.json", "--policy", "policy.json");
    }

    static void AssertNoExecutionEvidence(Result result)
    {
        Assert.NotEqual(0, result.Exit);
        Assert.Equal("", result.Out.Trim());
        Assert.DoesNotContain("\"steps\"", result.Out);
        Assert.DoesNotContain("passed", result.Out);
        Assert.Equal(0, result.ProcessCalls);
    }

    // The echo manifest produced by origin/main (727e3fd) before this change; "commit" varies per checkout.
    const string EchoEvidenceBefore = """
        {
          "schemaVersion": 2,
          "executor": "Fieri.Core.PlanExecutor",
          "plan": "examples/echo.json",
          "commit": null,
          "planHash": "8e69420e98a7d0c7d07907f8ec64e70b12b2dd227f39e9f1cf6f633acb85276a",
          "status": "Completed",
          "succeeded": true,
          "error": null,
          "capabilities": [
            { "name": "echo", "version": null, "effect": "none", "inputSchema": { "message": "string" }, "outputSchema": { "message": "string" } }
          ],
          "steps": [
            { "name": "one", "capability": "echo", "command": null, "argv": null, "result": "passed", "exitCode": null, "error": null }
          ]
        }
        """;

    // AC1: no --policy, examples/echo.json, exit 0 and the same evidence as before the change.
    [Fact] public async Task WithoutPolicy_EchoExample_ExitsZeroWithUnchangedEvidence()
    {
        var result = await Cli(RepoRoot(), "run", "examples/echo.json");
        Assert.Equal(0, result.Exit);
        Assert.DoesNotContain("policy", result.Err, StringComparison.OrdinalIgnoreCase);
        var actual = JsonNode.Parse(result.Out)!.AsObject();
        actual["commit"] = null;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(EchoEvidenceBefore), actual), actual.ToJsonString());
    }

    // AC2: the plan allows the capability (its rights do not limit it) but the policy does not list it.
    [Fact] public async Task CapabilityMissingFromPolicy_IsRefusedNamingCapabilityAndPolicy()
    {
        var result = await RunWithPolicy(
            """{"rights":{"writeRoot":".","network":true},"steps":[{"id":"say","capability":"echo","arguments":{"message":"hi"}}]}""",
            """{"allowedCapabilities":["Fieri.Process.Run"],"writeRoots":["."],"network":true}""");
        AssertNoExecutionEvidence(result);
        Assert.Contains("'echo'", result.Err);
        Assert.Contains("--policy", result.Err);
        Assert.Contains("allowedCapabilities", result.Err);
    }

    [Fact] public async Task ProcessCapabilityMissingFromPolicy_StartsNoProcess()
    {
        Write("plans/app.csproj", "<Project />");
        var plan = """{"steps":[{"id":"say","capability":"echo","arguments":{"message":"hi"}},{"id":"build","capability":"Fieri.Process.Run","arguments":{"command":"dotnet","argv":["build","plans/app.csproj"]}}]}""";
        var refused = await RunWithPolicy(plan, """{"allowedCapabilities":["echo"],"writeRoots":["."],"network":false}""");
        AssertNoExecutionEvidence(refused);
        Assert.Contains("'Fieri.Process.Run'", refused.Err);
        Assert.Contains("--policy", refused.Err);
        // Control: the same plan with the capability allowed does start the process.
        var allowed = await RunWithPolicy(plan, """{"allowedCapabilities":["echo","Fieri.Process.Run"],"writeRoots":["."],"network":false}""");
        Assert.Equal(0, allowed.Exit);
        Assert.Equal(1, allowed.ProcessCalls);
    }

    // AC3: a write the plan's own rights allow, but outside every policy write root.
    [Theory]
    [InlineData("elsewhere/out.txt")]
    [InlineData("report.txt")]
    public async Task WriteOutsidePolicyWriteRoots_IsRefusedNamingPathAndRoots(string path)
    {
        var result = await RunWithPolicy(
            $$$"""{"rights":{"writeRoot":"."},"steps":[{"id":"save","capability":"echo","arguments":{"message":"x"},"effects":{"writes":["{{{path}}}"]}}]}""",
            """{"allowedCapabilities":["echo"],"writeRoots":["out","logs"],"network":false}""");
        AssertNoExecutionEvidence(result);
        Assert.Contains($"'{path}'", result.Err);
        Assert.Contains("write root", result.Err);
        Assert.Contains(Path.Combine(dir.FullName, "out"), result.Err);
        Assert.Contains(Path.Combine(dir.FullName, "logs"), result.Err);
        Assert.False(File.Exists(Path.Combine(dir.FullName, "plans", path)));
    }

    [Fact] public async Task AbsoluteWriteOutsidePolicyWriteRoots_IsRefused()
    {
        var outside = Path.Combine(Path.GetTempPath(), "fieri-policy-outside.txt");
        var result = await RunWithPolicy(
            JsonSerializer.Serialize(new { steps = new[] { new { id = "save", capability = "echo", arguments = new { message = "x" }, effects = new { writes = new[] { outside } } } } }),
            """{"allowedCapabilities":["echo"],"writeRoots":["plans"],"network":false}""");
        AssertNoExecutionEvidence(result);
        Assert.Contains(outside, result.Err);
    }

    [Fact] public async Task EvidencePathOutsidePolicyWriteRoots_IsRefused()
    {
        var result = await RunWithPolicy(
            """{"evidence":"evidence.json","steps":[{"id":"say","capability":"echo","arguments":{"message":"x"}}]}""",
            """{"allowedCapabilities":["echo"],"writeRoots":["out"],"network":false}""");
        AssertNoExecutionEvidence(result);
        Assert.Contains("'evidence.json'", result.Err);
        Assert.False(File.Exists(Path.Combine(dir.FullName, "evidence.json")));
    }

    // AC4: the plan grants itself the network; the policy disables it.
    [Fact] public async Task NetworkStepWithPolicyNetworkFalse_IsRefused()
    {
        var result = await RunWithPolicy(
            """{"rights":{"network":true},"steps":[{"id":"ok","capability":"echo","arguments":{"message":"x"}},{"id":"fetch","capability":"echo","arguments":{"message":"x"},"effects":{"network":true}}]}""",
            """{"allowedCapabilities":["echo"],"writeRoots":["."],"network":false}""");
        AssertNoExecutionEvidence(result);
        Assert.Contains("network is disabled by policy", result.Err);
        Assert.Contains("'fetch'", result.Err);
    }

    // AC5: a policy allowing everything the plan needs runs every step to completion.
    [Fact] public async Task PolicyAllowingThePlan_RunsEveryStepToCompletion()
    {
        var result = await RunWithPolicy(
            """{"rights":{"writeRoot":"out","network":true},"steps":[{"id":"a","capability":"echo","arguments":{"message":"one"}},{"id":"b","capability":"echo","arguments":{"message":"two"},"effects":{"writes":["report.txt"],"network":true}},{"id":"c","capability":"echo","arguments":{"message":"three"},"effects":{"writes":["sub/c.txt"]}}]}""",
            """{"allowedCapabilities":["echo"],"writeRoots":["plans/out"],"network":true}""");
        Assert.True(result.Exit == 0, result.Err);
        using var doc = JsonDocument.Parse(result.Out);
        Assert.Equal("Completed", doc.RootElement.GetProperty("status").GetString());
        Assert.True(doc.RootElement.GetProperty("succeeded").GetBoolean());
        var steps = doc.RootElement.GetProperty("steps").EnumerateArray().ToArray();
        Assert.Equal(["a", "b", "c"], steps.Select(s => s.GetProperty("name").GetString()));
        Assert.All(steps, s => Assert.Equal("passed", s.GetProperty("result").GetString()));
    }

    [Fact] public async Task EchoPolicyExample_RunsEchoExample_PolicyBeforeOrAfterPlan()
    {
        var after = await Cli(RepoRoot(), "run", "examples/echo.json", "--policy", "examples/echo-policy.json");
        var before = await Cli(RepoRoot(), "run", "--policy", "examples/echo-policy.json", "examples/echo.json");
        foreach (var result in new[] { after, before })
        {
            Assert.True(result.Exit == 0, result.Err);
            using var doc = JsonDocument.Parse(result.Out);
            Assert.Equal("Completed", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal("passed", doc.RootElement.GetProperty("steps")[0].GetProperty("result").GetString());
        }
    }

    // The plan can only narrow the policy: its own rights still refuse what the policy would allow.
    [Fact] public async Task PlanRightsStillNarrowAWiderPolicy()
    {
        const string policy = """{"allowedCapabilities":["echo"],"writeRoots":["."],"network":true}""";
        var network = await RunWithPolicy(
            """{"rights":{"network":false},"steps":[{"id":"fetch","capability":"echo","arguments":{"message":"x"},"effects":{"network":true}}]}""", policy);
        AssertNoExecutionEvidence(network);
        Assert.Contains("requests network access, but the plan has no network right", network.Err);
        // Inside the policy's write root (the temp folder) but outside the plan's own root (plans/out).
        var insidePolicy = Path.Combine(dir.FullName, "plans", "plan-folder.txt");
        var write = await RunWithPolicy(
            JsonSerializer.Serialize(new { rights = new { writeRoot = "out" }, steps = new[] { new { id = "save", capability = "echo", arguments = new { message = "x" }, effects = new { writes = new[] { insidePolicy } } } } }), policy);
        AssertNoExecutionEvidence(write);
        Assert.Contains("outside its allowed root", write.Err);
    }

    // AC6: a malformed policy or a missing path: nonzero, diagnostic with the path and the error, nothing runs.
    [Theory]
    [InlineData("{ not json", "invalid JSON")]
    [InlineData("[]", "must be a JSON object")]
    [InlineData("""{"writeRoots":["."],"network":false}""", "missing required property 'allowedCapabilities'")]
    [InlineData("""{"allowedCapabilities":["echo"],"network":false}""", "missing required property 'writeRoots'")]
    [InlineData("""{"allowedCapabilities":["echo"],"writeRoots":["."]}""", "missing required property 'network'")]
    [InlineData("""{"allowedCapabilities":"echo","writeRoots":["."],"network":false}""", "'allowedCapabilities' must be an array of strings")]
    [InlineData("""{"allowedCapabilities":["echo"],"writeRoots":[""],"network":false}""", "'writeRoots' must contain only non-empty strings")]
    [InlineData("""{"allowedCapabilities":["echo"],"writeRoots":["."],"network":"no"}""", "'network' must be true or false")]
    [InlineData("""{"allowedCapabilities":["echo"],"writeRoots":["."],"network":false,"extra":1}""", "unknown property 'extra'")]
    [InlineData("""{"allowedCapabilities":["echo"],"allowedCapabilities":["echo"],"writeRoots":["."],"network":false}""", "duplicate property 'allowedCapabilities'")]
    public async Task MalformedPolicy_IsRefusedNamingFileAndError_NothingRuns(string policyJson, string error)
    {
        Write("plans/app.csproj", "<Project />");
        var result = await RunWithPolicy(
            """{"steps":[{"id":"build","capability":"Fieri.Process.Run","arguments":{"command":"dotnet","argv":["build","plans/app.csproj"]}}]}""",
            policyJson);
        AssertNoExecutionEvidence(result);
        Assert.Contains("policy.json", result.Err);
        Assert.Contains("--policy", result.Err);
        Assert.Contains(error, result.Err);
    }

    [Fact] public async Task MissingPolicyFile_IsRefusedNamingPath_NothingRuns()
    {
        Write("plans/app.csproj", "<Project />");
        Write("plans/plan.json", """{"steps":[{"id":"build","capability":"Fieri.Process.Run","arguments":{"command":"dotnet","argv":["build","plans/app.csproj"]}}]}""");
        var result = await Cli(dir.FullName, "run", "plans/plan.json", "--policy", "policies/absent.json");
        AssertNoExecutionEvidence(result);
        Assert.Contains("policies/absent.json", result.Err);
        Assert.Contains("file not found", result.Err);
    }

    [Theory]
    [InlineData("analyze", "examples/invalid.csx", "--policy", "examples/echo-policy.json")]
    [InlineData("run", "examples/echo.json", "--policy")]
    [InlineData("run", "--policy", "examples/echo-policy.json")]
    [InlineData("run", "--policy", "--policy", "examples/echo.json")]
    [InlineData("self-check", "--policy", "examples/echo-policy.json")]
    public async Task PolicyIsOnlyAcceptedByRunWithAFileAndAPlan(params string[] args)
    {
        var result = await Cli(RepoRoot(), args);
        Assert.Equal(2, result.Exit);
        Assert.Equal("", result.Out);
        Assert.Contains("Usage", result.Err);
    }

    [Fact] public async Task Executor_PolicyDenied_RunsNoStep()
    {
        var registry = new CapabilityRegistry();
        var ran = 0;
        CapabilityHandler handler = (input, _) => { ran++; return ValueTask.FromResult(input.Clone()); };
        registry.Register("a", ObjectSchema.Empty, ObjectSchema.Empty, CapabilityEffect.None, handler);
        registry.Register("net.get", ObjectSchema.Empty, ObjectSchema.Empty, CapabilityEffect.Network, handler);
        var empty = JsonSerializer.SerializeToElement(new { });
        var rights = new EffectRights(dir.FullName, Network: true);
        var policy = new RunPolicy(["a", "net.get"], [dir.FullName], Network: false);
        var executor = new PlanExecutor(registry);

        var denied = await executor.ExecuteAsync(new Plan([new Step("ok", "a", empty), new Step("n", "net.get", empty)]), null, rights, policy);
        Assert.Equal(ExecutionStatus.PolicyDenied, denied.Status);
        Assert.Contains("network is disabled by policy", denied.Error);
        Assert.Empty(denied.Steps);
        Assert.Equal(0, ran);

        var allowed = await executor.ExecuteAsync(new Plan([new Step("ok", "a", empty), new Step("n", "net.get", empty)]), null, rights, policy with { Network = true });
        Assert.Equal(ExecutionStatus.Completed, allowed.Status);
        Assert.Equal(2, ran);
    }

    [Fact] public void RelativeWriteRootsResolveAgainstThePolicyFolder()
    {
        var policy = RunPolicy.Parse("""{"allowedCapabilities":[],"writeRoots":["out","/abs/root"],"network":false}""", dir.FullName);
        Assert.Equal(Path.Combine(dir.FullName, "out"), policy.WriteRoots[0]);
        Assert.Equal(Path.GetFullPath("/abs/root"), policy.WriteRoots[1]);
        Assert.Empty(policy.AllowedCapabilities);
    }
}
