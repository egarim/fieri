using System.Text.Json;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

// T-FIE-24: a process policy may opt in to one filtered `dotnet test` step. The policy must declare
// the repository trusted and allow the test filter; the argv must be exactly
// "test <project> --filter <value>" with the value in one of four forms. Everything else is refused
// before the process runner is invoked, so it is a plan-execution check, not an OS boundary (R-SEC1).
public sealed class TestFilterPolicyTests : IDisposable
{
    const string TrustedAllow = """{"allowedCapabilities":["Fieri.Process.Run"],"writeRoots":["."],"network":false,"trustedRepository":true,"allowTestFilter":true}""";
    const string AllowButUntrusted = """{"allowedCapabilities":["Fieri.Process.Run"],"writeRoots":["."],"network":false,"trustedRepository":false,"allowTestFilter":true}""";
    const string WithoutAllowance = """{"allowedCapabilities":["Fieri.Process.Run"],"writeRoots":["."],"network":false}""";

    static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "Fieri.slnx"))) return d.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    readonly DirectoryInfo work = Directory.CreateTempSubdirectory("fieri-test-filter-");

    public TestFilterPolicyTests() =>
        // ProcessPolicy requires the project or solution path to exist inside the working directory.
        File.WriteAllText(Path.Combine(work.FullName, "Fieri.slnx"), "<Solution />");

    public void Dispose() { try { work.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    // Records every invocation; a refused plan must leave this empty.
    sealed class RecordingRunner : IProcessRunner
    {
        public List<ProcessInvocation> Calls { get; } = [];
        public Task<ProcessRunResult> RunAsync(ProcessInvocation invocation, CancellationToken cancellationToken)
        {
            Calls.Add(invocation);
            return Task.FromResult(invocation.IsTest
                ? new ProcessRunResult(0, new TestCounts(1, 1, 0, 0))
                : new ProcessRunResult(0));
        }
    }

    sealed record Result(int Exit, string Out, string Err, IReadOnlyList<ProcessInvocation> Calls);

    static string Plan(params string[] argv) => JsonSerializer.Serialize(new
    {
        steps = new[] { new { id = "filter", capability = ProcessCapability.Name, arguments = new { command = "dotnet", argv } } },
    });

    async Task<Result> Run(string planJson, string policyJson, string? workingDirectory = null)
    {
        var root = workingDirectory ?? work.FullName;
        File.WriteAllText(Path.Combine(root, "plan.json"), planJson);
        File.WriteAllText(Path.Combine(root, "policy.json"), policyJson);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var runner = new RecordingRunner();
        var exit = await Program.RunAsync(["run", "plan.json", "--policy", "policy.json"], stdout, stderr, root, runner);
        return new(exit, stdout.ToString(), stderr.ToString(), runner.Calls);
    }

    static void AssertRefused(Result result)
    {
        Assert.NotEqual(0, result.Exit);
        Assert.Equal("", result.Out.Trim());
        Assert.Empty(result.Calls);
    }

    // AC1: the four allowed forms are authorized and the runner receives exactly the plan's argv.
    public static TheoryData<string> AllowedValues => new()
    {
        "Category!=Live",
        "Category=Unit",
        "FullyQualifiedName~Fieri.Tests",
        "FullyQualifiedName=Fieri.Tests.CliTests.Method",
    };

    [Theory]
    [MemberData(nameof(AllowedValues))]
    public async Task AllowedFilterForms_Authorize_AndReachRunner(string value)
    {
        var argv = new[] { "test", "Fieri.slnx", "--filter", value };
        var result = await Run(Plan(argv), TrustedAllow);
        Assert.True(result.Exit == 0, result.Err);
        var call = Assert.Single(result.Calls);
        Assert.Equal("dotnet", call.Command);
        Assert.Equal(argv, call.Argv.ToArray());
    }

    // AC2: values outside the four forms are refused before the runner runs, naming the step, the
    // offending value and the four allowed forms.
    public static TheoryData<string> DisallowedValues => new()
    {
        "Category!=Live&Category=Unit",
        "Name~Foo",
        "Category=Live|Category=Unit",
        "Category=",
        "FullyQualifiedName~Fieri Tests",
        "FullyQualifiedName~A;B",
        "Category=Unit\n",
        "FullyQualifiedName~Fieri\n",
    };

    [Theory]
    [MemberData(nameof(DisallowedValues))]
    public async Task DisallowedFilterValues_AreRefused_BeforeRun(string value)
    {
        var result = await Run(Plan("test", "Fieri.slnx", "--filter", value), TrustedAllow);
        AssertRefused(result);
        Assert.Contains("'filter'", result.Err);
        Assert.Contains($"'{value}'", result.Err);
        Assert.Contains("Category!=Name", result.Err);
        Assert.Contains("Category=Name", result.Err);
        Assert.Contains("FullyQualifiedName~Name", result.Err);
        Assert.Contains("FullyQualifiedName=Ns.Class.Method", result.Err);
    }

    // AC3: exactly one --filter is required; none, two, or the joined --filter=value form are refused.
    public static TheoryData<string[]> WrongFilterCounts => new()
    {
        new[] { "test", "Fieri.slnx" },
        new[] { "test", "Fieri.slnx", "--filter", "Category=Unit", "--filter", "Category=Live" },
        new[] { "test", "Fieri.slnx", "--filter=Category=Unit" },
    };

    [Theory]
    [MemberData(nameof(WrongFilterCounts))]
    public async Task FilterCount_MustBeExactlyOne(string[] argv)
    {
        var result = await Run(Plan(argv), TrustedAllow);
        AssertRefused(result);
        Assert.Contains("'filter'", result.Err);
        Assert.Contains("--filter", result.Err);
    }

    // AC4: a filter may not bring other arguments, and a filter value may not start with '-'.
    public static TheoryData<string[]> AddedArguments => new()
    {
        new[] { "test", "Fieri.slnx", "--filter", "Category=Unit", "--logger", "trx" },
        new[] { "test", "Fieri.slnx", "--filter", "Category=Unit", "--configuration", "Release" },
        new[] { "test", "Fieri.slnx", "--filter", "Category=Unit", "--settings", "x.runsettings" },
        new[] { "test", "Fieri.slnx", "--filter", "Category=Unit", "--no-build" },
        new[] { "test", "Fieri.slnx", "--filter", "Category=Unit", "--blame" },
        new[] { "test", "Fieri.slnx", "--filter", "Category=Unit", "--" },
        new[] { "test", "Fieri.slnx", "--filter", "Category=Unit", "extra.csproj" },
        new[] { "test", "Fieri.slnx", "--filter", "-Category=Unit" },
    };

    [Theory]
    [MemberData(nameof(AddedArguments))]
    public async Task FilterCannotAddArguments(string[] argv)
    {
        var result = await Run(Plan(argv), TrustedAllow);
        AssertRefused(result);
        Assert.Contains("'filter'", result.Err);
    }

    // AC4: the policy layer itself refuses an option (or anything that is not a project path) in the
    // project position, without relying on the later ProcessPolicy.Check call.
    [Theory]
    [InlineData("--logger")]
    [InlineData("-v")]
    [InlineData("../Fieri.slnx")]
    [InlineData("Fieri.slnx\n")]
    public void RunPolicy_RefusesNonProjectInProjectPosition(string project)
    {
        var policy = new RunPolicy([ProcessCapability.Name], ["."], Network: false, TrustedRepository: true, AllowTestFilter: true);
        var step = new Step("filter", ProcessCapability.Name, JsonSerializer.SerializeToElement(new
        {
            command = "dotnet",
            argv = new[] { "test", project, "--filter", "Category=Unit" },
        }));
        var violation = policy.Violation(step, null, work.FullName);
        Assert.NotNull(violation);
        Assert.Contains("'filter'", violation);

        var ok = new Step("filter", ProcessCapability.Name, JsonSerializer.SerializeToElement(new
        {
            command = "dotnet",
            argv = new[] { "test", "Fieri.slnx", "--filter", "Category=Unit" },
        }));
        Assert.Null(policy.Violation(ok, null, work.FullName));
    }

    // AC5: allowing the filter is not enough; the policy must also declare the repository trusted.
    [Fact]
    public async Task UntrustedPolicy_RefusesTestFilter()
    {
        var result = await Run(Plan("test", "Fieri.slnx", "--filter", "Category=Unit"), AllowButUntrusted);
        AssertRefused(result);
        Assert.Contains("repository must be declared trusted", result.Err);
    }

    // AC6: the allowance is opt-in; a policy without it still refuses the filter.
    [Fact]
    public async Task WithoutAllowance_TestFilterStillRefused()
    {
        var result = await Run(Plan("test", "Fieri.slnx", "--filter", "Category=Unit"), WithoutAllowance);
        AssertRefused(result);
        Assert.Contains("does not allow one", result.Err);
    }

    // The allowance is opt-in, so a run without any --policy refuses a filtered test step as well.
    [Fact]
    public async Task WithoutAnyPolicy_TestFilterStillRefused()
    {
        File.WriteAllText(Path.Combine(work.FullName, "plan.json"), Plan("test", "Fieri.slnx", "--filter", "Category=Unit"));
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var runner = new RecordingRunner();
        var exit = await Program.RunAsync(["run", "plan.json"], stdout, stderr, work.FullName, runner);
        Assert.NotEqual(0, exit);
        Assert.Equal("", stdout.ToString().Trim());
        Assert.Empty(runner.Calls);
        Assert.Contains("requires a --policy", stderr.ToString());
    }

    // AC7: the checked-in examples are authorized together, and docs/ describes the forms, the
    // trusted-repository requirement and the R-SEC1 limit.
    [Fact]
    public async Task ExampleTestFilterPlan_Authorizes()
    {
        var root = RepoRoot();
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var runner = new RecordingRunner();
        var exit = await Program.RunAsync(
            ["run", "examples/test-filter.json", "--policy", "examples/test-filter-policy.json"],
            stdout, stderr, root, runner);
        Assert.True(exit == 0, stderr.ToString());
        var call = Assert.Single(runner.Calls);
        Assert.Equal(["test", "Fieri.slnx", "--filter", "Category=Unit"], call.Argv.ToArray());

        var docs = File.ReadAllText(Path.Combine(root, "docs", "ARCHITECTURE.md"));
        Assert.Contains("Category!=Name", docs);
        Assert.Contains("Category=Name", docs);
        Assert.Contains("FullyQualifiedName~Name", docs);
        Assert.Contains("FullyQualifiedName=Ns.Class.Method", docs);
        Assert.Contains("trustedRepository", docs);
        Assert.Contains("R-SEC1", docs);
    }
}
