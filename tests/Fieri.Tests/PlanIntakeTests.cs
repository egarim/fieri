using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fieri.Core;
using Fieri.Mcp;
using Xunit;
using FieriCli = Fieri.Cli.Program;

namespace Fieri.Tests;

// T-FIE-52: strict plan intake. PlanCodec.ParseStrict refuses an oversize plan, a field named twice in any
// case and an unknown step field; fieri run and MCP run_plan/validate_plan use it, PlanCodec.Parse stays lenient.
public sealed class PlanIntakeTests : IDisposable
{
    const string DuplicateCapability = """
        {"steps":[{"id":"one","capability":"echo","Capability":"echo","arguments":{"message":"hi"}}]}
        """;
    const string UnknownStepField = """
        {"steps":[{"id":"one","capability":"echo","arguments":{"message":"hi"},"command":"rm"}]}
        """;
    const string EchoPolicy = """
        {"allowedCapabilities":["echo"],"writeRoots":["."],"network":false}
        """;

    readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("fieri-plan-intake-");

    public void Dispose()
    {
        try { dir.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "Fieri.slnx"))) return d.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    sealed class CountingRunner : IProcessRunner
    {
        public List<ProcessInvocation> Calls { get; } = [];
        public Task<ProcessRunResult> RunAsync(ProcessInvocation invocation, CancellationToken cancellationToken)
        {
            Calls.Add(invocation);
            return Task.FromResult(new ProcessRunResult(0));
        }
    }

    [Fact]
    public void ExamplesPassStrict()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "examples", "echo.json"));
        var strict = PlanCodec.ParseStrict(source);
        var lenient = PlanCodec.Parse(source);
        Assert.Equal(PlanCodec.Fingerprint(lenient), PlanCodec.Fingerprint(strict));
        var step = Assert.Single(strict.Steps);
        Assert.Equal("one", step.Id);
        Assert.Equal("echo", step.Capability);
        Assert.Equal(lenient.Steps[0].Arguments.GetRawText(), step.Arguments.GetRawText());
    }

    [Theory]
    [InlineData("capability", "Capability")]
    [InlineData("capability", "capability")]
    [InlineData("CAPABILITY", "capability")]
    public void DuplicateCapabilityAnyCaseRefused(string first, string second)
    {
        var json = $$"""{"steps":[{"id":"one","{{first}}":"echo","arguments":{"message":"hi"},"{{second}}":"Fieri.Process.Run"}]}""";
        var ex = Assert.Throws<ArgumentException>(() => PlanCodec.ParseStrict(json));
        Assert.Contains("more than once", ex.Message);
        Assert.Contains("step 0", ex.Message);
    }

    [Fact]
    public void UnknownStepFieldRefused()
    {
        var ex = Assert.Throws<ArgumentException>(() => PlanCodec.ParseStrict(UnknownStepField));
        Assert.Contains("unknown field 'command'", ex.Message);
        // Every field Step defines is still accepted, in any case.
        PlanCodec.ParseStrict("""
            {"steps":[{"ID":"one","Capability":"echo","Arguments":{"message":"hi"},"inputs":{},"outputs":{},"effects":{"network":false}}]}
            """);
    }

    [Fact]
    public void ParseStillLenient()
    {
        var duplicate = PlanCodec.Parse(DuplicateCapability);
        Assert.Equal("echo", Assert.Single(duplicate.Steps).Capability);
        var unknown = PlanCodec.Parse(UnknownStepField);
        Assert.Equal("echo", Assert.Single(unknown.Steps).Capability);
        var large = OversizePlan();
        Assert.True(Encoding.UTF8.GetByteCount(large) > PlanCodec.MaxPlanBytes);
        Assert.Single(PlanCodec.Parse(large).Steps);
    }

    [Fact]
    public void OversizePlanRefused()
    {
        var large = OversizePlan();
        var ex = Assert.Throws<ArgumentException>(() => PlanCodec.ParseStrict(large));
        Assert.Contains("limit", ex.Message);

        // The limit counts UTF-8 bytes, not characters: a plan under the limit in characters but over it in bytes is refused.
        var multiByte = PlanWithMessage(new string('é', PlanCodec.MaxPlanBytes / 2 + 16));
        Assert.True(multiByte.Length < PlanCodec.MaxPlanBytes);
        Assert.True(Encoding.UTF8.GetByteCount(multiByte) > PlanCodec.MaxPlanBytes);
        Assert.Throws<ArgumentException>(() => PlanCodec.ParseStrict(multiByte));

        // A plan of exactly MaxPlanBytes is accepted.
        var empty = PlanWithMessage("");
        var exact = PlanWithMessage(new string('a', PlanCodec.MaxPlanBytes - Encoding.UTF8.GetByteCount(empty)));
        Assert.Equal(PlanCodec.MaxPlanBytes, Encoding.UTF8.GetByteCount(exact));
        Assert.Single(PlanCodec.ParseStrict(exact).Steps);
    }

    [Fact]
    public async Task CliRunRefusesDuplicateNothingRuns()
    {
        const string plan = """
            {"evidence":"evidence.json","steps":[{"id":"one","capability":"Fieri.Process.Run","Capability":"Fieri.Process.Run","arguments":{"command":"dotnet","argv":["build","App.csproj"]}}]}
            """;
        File.WriteAllText(Path.Combine(dir.FullName, "plan.json"), plan);
        File.WriteAllText(Path.Combine(dir.FullName, "App.csproj"), "<Project />");
        var runner = new CountingRunner();
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var exit = await FieriCli.RunAsync(["run", "plan.json"], stdout, stderr, dir.FullName, runner, runner);

        Assert.NotEqual(0, exit);
        Assert.Empty(runner.Calls);
        Assert.False(File.Exists(Path.Combine(dir.FullName, "evidence.json")));
        Assert.Equal("", stdout.ToString());
        Assert.Contains("more than once", stderr.ToString());

        // Control: the same plan with one capability field does reach the runner.
        File.WriteAllText(Path.Combine(dir.FullName, "plan.json"), plan.Replace("\"Capability\":\"Fieri.Process.Run\",", ""));
        await FieriCli.RunAsync(["run", "plan.json"], new StringWriter(), new StringWriter(), dir.FullName, runner, runner);
        Assert.Single(runner.Calls);
    }

    [Fact]
    public async Task McpRunPlanRefusesDuplicate()
    {
        var policy = RunPolicy.Parse(EchoPolicy, dir.FullName);

        var (refused, refusal) = await CallMcp(policy, "run_plan", DuplicateCapability);
        Assert.True(refused);
        Assert.Contains("more than once", (string?)refusal["error"]);
        Assert.Null(refusal["steps"]);

        // Control: the same plan with one capability field runs its echo step.
        var (failed, manifest) = await CallMcp(policy, "run_plan", DuplicateCapability.Replace("\"Capability\":\"echo\",", ""));
        Assert.False(failed);
        Assert.Equal("Completed", (string?)manifest["status"]);
        Assert.Single(manifest["steps"]!.AsArray());
    }

    [Fact]
    public async Task McpValidatePlanRefusesStrict()
    {
        foreach (var plan in new[] { DuplicateCapability, UnknownStepField, OversizePlan() })
        {
            var (_, result) = await CallMcp(null, "validate_plan", plan);
            Assert.False((bool)result["valid"]!);
        }
        var (_, valid) = await CallMcp(null, "validate_plan", File.ReadAllText(Path.Combine(RepoRoot(), "examples", "echo.json")));
        Assert.True((bool)valid["valid"]!);
    }

    static string PlanWithMessage(string message) =>
        $$$"""{"steps":[{"id":"one","capability":"echo","arguments":{"message":"{{{message}}}"}}]}""";

    static string OversizePlan() => PlanWithMessage(new string('a', PlanCodec.MaxPlanBytes));

    // Sends one tools/call to an in-process MCP server in the temp folder and returns its tool result.
    async Task<(bool IsError, JsonObject Body)> CallMcp(RunPolicy? policy, string tool, string planJson)
    {
        // The plan is spliced in as raw text so a field named twice reaches the server unchanged.
        var text = $$$$"""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"{{{{tool}}}}","arguments":{"plan":{{{{planJson.Trim()}}}}}}}""";
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(text + "\n"));
        using var output = new MemoryStream();
        await new McpServer(policy, dir.FullName, new StringWriter()).RunAsync(input, output);
        var response = Assert.Single(Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        var result = JsonNode.Parse(response)!["result"]!.AsObject();
        return ((bool)result["isError"]!, JsonNode.Parse((string)result["content"]![0]!["text"]!)!.AsObject());
    }
}
