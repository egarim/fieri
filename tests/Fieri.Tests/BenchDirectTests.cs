using System.Text.Json.Nodes;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

namespace Fieri.Tests;

// T-FIE-57: fieri bench --direct takes the command lines from the self-check plan, runs the same commands
// directly (no Fieri preflight, executor or evidence) and reports an overhead object. The direct runs below
// start real processes; no test runs the real self-check commands directly, because `dotnet test` would then
// run this suite inside itself.
public sealed class BenchDirectTests : IDisposable
{
    readonly string directory = Directory.CreateTempSubdirectory("fieri-bench-direct-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(directory, true); } catch (IOException) { }
    }

    static Plan ProcessPlan(params string[] argv) =>
        PlanCodec.Parse(new JsonObject
        {
            ["steps"] = new JsonArray(new JsonObject
            {
                ["id"] = "direct",
                ["capability"] = "Fieri.Process.Run",
                ["arguments"] = new JsonObject { ["argv"] = new JsonArray(argv.Select(a => (JsonNode)a!).ToArray()) },
            }),
        }.ToJsonString());

    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    [Fact]
    public async Task BenchDirectRun_BuildsArgvFromSelfCheckPlan_AndRunsSameCommandsDirectly()
    {
        var plan = ProcessPlan("echo", "direct-bench");
        var log = new StringWriter();

        var overhead = await Bench.RunDirectAsync(plan, null, 0, 2, directory, log, CancellationToken.None);

        Assert.Equal(1, overhead["commandCount"]!.GetValue<int>());
        var command = Assert.Single(overhead["commands"]!.AsArray())!;
        Assert.Equal("direct", command["step"]!.GetValue<string>());
        Assert.Equal(["echo", "direct-bench"], command["argv"]!.AsArray().Select(a => a!.GetValue<string>()).ToArray());
        Assert.Equal(0, command["exitCode"]!.GetValue<int>());
        Assert.Equal(2, overhead["directSamplesMs"]!.AsArray().Count);
        Assert.True(overhead["directMedianMs"]!.GetValue<double>() >= 0);
        // Without a through-Fieri median nothing is compared.
        Assert.Null(overhead["throughFieriMedianMs"]);
        Assert.Null(overhead["overheadMs"]);
        Assert.Null(overhead["overheadRatio"]);
    }

    [Fact]
    public void CliBenchDirectOption_IsParsed()
    {
        var options = Bench.ParseOptions(["--direct"]);
        Assert.Null(options.Error);
        Assert.True(options.Direct);

        // As the CLI sees it: the arguments after "bench".
        string[] args = ["bench", "--direct"];
        Assert.True(Bench.ParseOptions(args[1..]).Direct);
        Assert.False(Bench.ParseOptions([]).Direct);
        Assert.NotNull(Bench.ParseOptions(["--direct", "--direct"]).Error);
    }

    [Fact]
    public void DirectCommands_OfTheSelfCheckPlan_AreCommandFollowedByArgv()
    {
        var plan = Bench.SelfCheckPlan();
        var commands = Bench.DirectCommands(plan);
        Assert.Equal(["restore", "build", "test"], commands.Select(c => c.StepId).ToArray());
        Assert.Equal(["dotnet", "restore", "Fieri.slnx"], commands[0].Argv);
        Assert.Equal(["dotnet", "build", "Fieri.slnx", "-c", "Release"], commands[1].Argv);
        Assert.Equal(["dotnet", "test", "Fieri.slnx", "-c", "Release"], commands[2].Argv);
    }

    [Fact]
    public async Task Overhead_IsThroughFieriMedianMinusDirectMedian()
    {
        var overhead = await Bench.RunDirectAsync(ProcessPlan("echo", "direct-bench"), 100000, 0, 1, directory, TextWriter.Null, CancellationToken.None);
        var direct = overhead["directMedianMs"]!.GetValue<double>();
        Assert.Equal(100000, overhead["throughFieriMedianMs"]!.GetValue<double>());
        Assert.Equal(Math.Round(100000 - direct, 3), overhead["overheadMs"]!.GetValue<double>());
        Assert.True(overhead["overheadRatio"]!.GetValue<double>() > 1);
    }

    [Fact]
    public async Task FailingDirectCommand_StopsTheBench()
    {
        var ex = await Assert.ThrowsAsync<BenchFailedException>(() =>
            Bench.RunDirectAsync(ProcessPlan("false"), null, 0, 1, directory, TextWriter.Null, CancellationToken.None));
        Assert.Equal(Bench.DirectCase, ex.Case);
        Assert.Contains("exited 1", ex.Message);
    }

    [Fact]
    public void NonProcessStep_IsRefused()
    {
        var plan = PlanCodec.Parse("""{"steps":[{"id":"e","capability":"echo","arguments":{"message":"x"}}]}""");
        var ex = Assert.Throws<BenchFailedException>(() => Bench.DirectCommands(plan));
        Assert.Contains("Fieri.Process.Run", ex.Message);
    }

    [Fact]
    public async Task Cli_DirectTwiceExitsTwo_AndHelpNamesDirect()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        Assert.Equal(2, await Program.RunAsync(["bench", "--direct", "--direct"], stdout, stderr, RepoRoot()));
        Assert.Equal("", stdout.ToString());
        Assert.Contains("--direct is given twice", stderr.ToString());

        stdout = new StringWriter();
        Assert.Equal(0, await Program.RunAsync(["bench", "--help"], stdout, new StringWriter(), RepoRoot()));
        Assert.Contains("--direct", stdout.ToString());
        Assert.Contains("overheadMs", stdout.ToString());
    }
}
