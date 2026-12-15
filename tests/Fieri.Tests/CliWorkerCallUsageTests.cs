using System.Diagnostics;
using Xunit;
using Fieri.Cli;
using Fieri.Core;

// T-FIE-54: the worker-call usage lists every isolation mode the parser accepts, jobobject included,
// in both places it is printed, and the unknown-mode and non-Windows jobobject exits stay pinned.
// T-FIE-59: seatbelt is listed too, and is parsed as a known mode that refuses off macOS.
// T-FIE-72: appcontainer is listed too; "--isolation appcontainer" is accepted as the opt-in switch and
// refuses off Windows by name, and a call with no switch still uses the default plain worker.
public sealed class CliWorkerCallUsageTests
{
    const string Modes = "default|mxc|bwrap|jobobject|seatbelt|appcontainer";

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

    [Fact]
    public async Task AppContainerSwitchIsOptIn()
    {
        // The usage line offers appcontainer, and an unknown mode through the new spelling is still refused.
        var (_, helpOut, helpErr) = await Invoke("--help");
        Assert.Contains("seatbelt|appcontainer]", helpOut + helpErr);
        var (unknownExit, unknownOut, unknownErr) = await Invoke("worker-call", "--isolation", "unknown", "hello");
        Assert.Equal(2, unknownExit);
        Assert.Equal("", unknownOut);
        Assert.Contains("Unknown WorkerIsolation 'unknown'", unknownErr);

        // The default call is unchanged: with no switch and no FIERI_WORKER_ISOLATION, the real CLI starts
        // its plain worker, gets the echo back and never mentions AppContainer.
        var (defaultExit, defaultOut, defaultErr) = await RunCli("worker-call", "hello");
        Assert.True(defaultExit == 0, $"default worker-call exited {defaultExit}: {defaultErr}");
        Assert.Contains("hello", defaultOut);
        Assert.DoesNotContain("AppContainer", defaultOut + defaultErr, StringComparison.OrdinalIgnoreCase);

        if (OperatingSystem.IsWindows()) return; // on Windows appcontainer is supported; the refusal does not apply

        foreach (var flag in new[] { "--isolation", "--worker-isolation" })
        {
            var (exit, output, error) = await Invoke("worker-call", flag, "appcontainer", "hello");
            Assert.NotEqual(0, exit);
            Assert.Equal(3, exit); // a refusal, not the usage error (2)
            Assert.Equal("", output);
            Assert.Contains("AppContainer", error);
            Assert.Contains(AppContainerIsolation.NotWindowsRefusal, error);
            Assert.DoesNotContain("Unknown WorkerIsolation", error);
            Assert.DoesNotContain("Usage:", error);
            // No fallback: no other mode's refusal or start is reported.
            foreach (var other in new[] { "bwrap", "seatbelt", "jobobject", "mxc", "Job Object" })
                Assert.DoesNotContain(other, error, StringComparison.OrdinalIgnoreCase);
        }
    }

    // Runs the built CLI as its own process, so the default worker-call really starts its own worker.
    static async Task<(int Exit, string Out, string Err)> RunCli(params string[] args)
    {
        var cli = Path.Combine(AppContext.BaseDirectory, "Fieri.Cli.dll");
        Assert.True(File.Exists(cli), $"Fieri.Cli.dll not found next to the tests at {cli}.");
        var host = Environment.ProcessPath is { } current && Path.GetFileNameWithoutExtension(current) == "dotnet"
            ? current
            : Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } path && File.Exists(path) ? path : "dotnet";
        var root = Directory.CreateTempSubdirectory("fieri-t-fie-72-cli-").FullName;
        try
        {
            var start = new ProcessStartInfo(host)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                WorkingDirectory = root,
            };
            start.ArgumentList.Add(cli);
            foreach (var argument in args) start.ArgumentList.Add(argument);
            start.Environment.Remove(WorkerIsolationSetting.EnvironmentVariable);
            start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            start.Environment["DOTNET_NOLOGO"] = "1";

            using var process = Process.Start(start)!;
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await process.WaitForExitAsync(deadline.Token);
            return (process.ExitCode, await stdoutTask, await stderrTask);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
