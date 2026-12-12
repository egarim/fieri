using Xunit;
using Fieri.Cli;
using Fieri.Core;

// T-FIE-54: the worker-call usage lists every isolation mode the parser accepts, jobobject included,
// in both places it is printed, and the unknown-mode and non-Windows jobobject exits stay pinned.
// T-FIE-59: seatbelt is listed too, and is parsed as a known mode that refuses off macOS.
public sealed class CliWorkerCallUsageTests
{
    const string Modes = "default|mxc|bwrap|jobobject|seatbelt";

    static async Task<(int Exit, string Out, string Err)> Invoke(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await Program.RunAsync(args, stdout, stderr, Path.GetTempPath());
        return (exit, stdout.ToString(), stderr.ToString());
    }

    static void AssertListsEveryMode(string output)
    {
        Assert.Contains("fieri worker-call [--worker-isolation " + Modes + "] [--root dir] message", output);
        foreach (var name in Enum.GetNames<WorkerIsolation>())
            Assert.Contains(name.ToLowerInvariant(), output);
    }

    [Fact]
    public async Task WorkerCallUsage_ListsEveryIsolationMode()
    {
        // Help output: the top-level usage, which carries the worker-call line.
        var (helpExit, helpOut, helpErr) = await Invoke("--help");
        Assert.Equal(2, helpExit);
        AssertListsEveryMode(helpOut + helpErr);

        // Invalid-usage output: worker-call without a message.
        var (invalidExit, _, invalidErr) = await Invoke("worker-call");
        Assert.Equal(2, invalidExit);
        Assert.StartsWith("Usage: fieri worker-call", invalidErr);
        AssertListsEveryMode(invalidErr);
    }

    [Fact]
    public async Task UnknownIsolationMode_Exits2_AndNamesJobobject()
    {
        var (exit, output, error) = await Invoke("worker-call", "--worker-isolation", "unknown", "hello");
        Assert.Equal(2, exit);
        Assert.Equal("", output);
        Assert.Contains("Unknown WorkerIsolation 'unknown'", error);
        Assert.Contains("jobobject", error);
        AssertListsEveryMode(error);
    }

    [Fact]
    public async Task JobObjectOnNonWindows_Exits3_WithNotWindowsRefusal()
    {
        if (OperatingSystem.IsWindows()) return; // on Windows jobobject is supported; the refusal does not apply

        var (exit, output, error) = await Invoke("worker-call", "--worker-isolation", "jobobject", "hello");
        Assert.Equal(3, exit);
        Assert.Equal("", output);
        Assert.Contains(JobObjectIsolation.NotWindowsRefusal, error);
    }

    [Fact]
    public async Task WorkerCall_SeatbeltIsolation_IsRecognised()
    {
        if (OperatingSystem.IsMacOS()) return; // on macOS seatbelt is supported; the refusal does not apply

        var (exit, output, error) = await Invoke("worker-call", "--worker-isolation", "seatbelt", "hello");
        Assert.NotEqual(0, exit);
        Assert.Equal(3, exit); // a refusal, not the usage error (2)
        Assert.Equal("", output);
        Assert.Contains("seatbelt", error);
        Assert.Contains("macOS", error);
        Assert.Contains(SeatbeltIsolation.NotMacOSRefusal, error);
        Assert.DoesNotContain("Unknown WorkerIsolation", error);
        Assert.DoesNotContain("Usage:", error);
    }
}
