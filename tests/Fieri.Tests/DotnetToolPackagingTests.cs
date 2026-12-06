using System.Diagnostics;
using System.Xml.Linq;
using Xunit;

// T-FIE-25: Fieri.Cli and Fieri.Mcp ship as .NET tools. The packages are built into ./artifacts by
// scripts/pack.sh and installed from that local folder; nothing is published to a feed.
public sealed class DotnetToolPackagingTests
{
    static readonly TimeSpan PackTimeout = TimeSpan.FromMinutes(5);
    static readonly TimeSpan ToolInstallTimeout = TimeSpan.FromMinutes(3);
    static readonly TimeSpan ToolRunTimeout = TimeSpan.FromSeconds(30);

    // The pack runs once for the whole class; every test that needs packages awaits the same task.
    static readonly Lazy<Task<string>> PackedArtifacts = new(PackAndCheckAsync);

    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    // AC2: `bash scripts/pack.sh` exits 0 and leaves both tool packages in ./artifacts.
    static async Task<string> PackAndCheckAsync()
    {
        var root = RepoRoot();
        var pack = await RunAsync("bash", ["scripts/pack.sh"], root, PackTimeout);
        Assert.False(pack.TimedOut, $"bash scripts/pack.sh did not finish within {PackTimeout}.");
        Assert.True(pack.Exit == 0, $"bash scripts/pack.sh exited {pack.Exit}.\nstdout:\n{pack.Out}\nstderr:\n{pack.Err}");

        var artifacts = Path.Combine(root, "artifacts");
        Assert.True(Directory.Exists(artifacts), "bash scripts/pack.sh did not create ./artifacts.");
        Assert.NotEmpty(Directory.GetFiles(artifacts, "Fieri.Cli.*.nupkg"));
        Assert.NotEmpty(Directory.GetFiles(artifacts, "Fieri.Mcp.*.nupkg"));
        return artifacts;
    }

    // A property from the project file, falling back to Directory.Build.props for shared values
    // such as Version.
    static string ProjectProperty(string projectPath, string name)
    {
        var root = RepoRoot();
        var value = XDocument.Load(Path.Combine(root, projectPath)).Descendants(name).FirstOrDefault()?.Value;
        value ??= XDocument.Load(Path.Combine(root, "Directory.Build.props")).Descendants(name).FirstOrDefault()?.Value;
        Assert.False(string.IsNullOrWhiteSpace(value), $"{projectPath} does not define {name} (nor does Directory.Build.props).");
        return value!;
    }

    // AC1: both projects are packed as tools with the expected command names, license and author.
    [Fact]
    public void PackedToolsDeclareCommandNames()
    {
        var projects = new[]
        {
            (Project: Path.Combine("src", "Fieri.Cli", "Fieri.Cli.csproj"), Command: "fieri"),
            (Project: Path.Combine("src", "Fieri.Mcp", "Fieri.Mcp.csproj"), Command: "fieri-mcp"),
        };

        foreach (var (project, command) in projects)
        {
            Assert.Equal("true", ProjectProperty(project, "PackAsTool"), ignoreCase: true);
            Assert.Equal(command, ProjectProperty(project, "ToolCommandName"));
            Assert.StartsWith("AGPL-3.0", ProjectProperty(project, "PackageLicenseExpression"), StringComparison.Ordinal);
            Assert.Contains("Jose Manuel Ojeda", ProjectProperty(project, "Authors"), StringComparison.Ordinal);
        }

        Assert.Matches(@"^\d+\.\d+\.\d+", ProjectProperty(projects[0].Project, "Version"));
    }

    // AC2: the pack script really produces both tool packages (the assertions are in PackAndCheckAsync).
    [Fact]
    public async Task PackScriptBuildsBothToolPackagesIntoArtifacts()
    {
        var artifacts = await PackedArtifacts.Value;
        Assert.Single(Directory.GetFiles(artifacts, "Fieri.Cli.*.nupkg"));
        Assert.Single(Directory.GetFiles(artifacts, "Fieri.Mcp.*.nupkg"));
    }

    // AC3: install Fieri.Cli from the local folder and run the installed `fieri --version`.
    [Fact]
    public async Task InstallsFieriFromLocalFolder()
    {
        var artifacts = await PackedArtifacts.Value;
        var toolPath = NewTempDirectory();
        try
        {
            var install = await RunAsync(
                "dotnet",
                ["tool", "install", "Fieri.Cli", "--add-source", artifacts, "--tool-path", toolPath, "--ignore-failed-sources"],
                RepoRoot(),
                ToolInstallTimeout);
            Assert.False(install.TimedOut, $"dotnet tool install Fieri.Cli did not finish within {ToolInstallTimeout}.");
            Assert.True(install.Exit == 0, $"dotnet tool install Fieri.Cli exited {install.Exit}.\nstdout:\n{install.Out}\nstderr:\n{install.Err}");

            var version = await RunAsync(InstalledCommand(toolPath, "fieri"), ["--version"], RepoRoot(), ToolRunTimeout);
            Assert.False(version.TimedOut, $"fieri --version did not finish within {ToolRunTimeout}.");
            Assert.True(version.Exit == 0, $"fieri --version exited {version.Exit}.\nstdout:\n{version.Out}\nstderr:\n{version.Err}");
            Assert.Equal(ProjectProperty(Path.Combine("src", "Fieri.Cli", "Fieri.Cli.csproj"), "Version"), version.Out.Trim());
        }
        finally
        {
            TryDelete(toolPath);
        }
    }

    // AC4: install Fieri.Mcp from the same folder, start `fieri-mcp` once with stdin redirected
    // and closed, and require a clean exit within 30 seconds.
    [Fact]
    public async Task StartsFieriMcpOnce()
    {
        var artifacts = await PackedArtifacts.Value;
        var toolPath = NewTempDirectory();
        try
        {
            var install = await RunAsync(
                "dotnet",
                ["tool", "install", "Fieri.Mcp", "--add-source", artifacts, "--tool-path", toolPath, "--ignore-failed-sources"],
                RepoRoot(),
                ToolInstallTimeout);
            Assert.False(install.TimedOut, $"dotnet tool install Fieri.Mcp did not finish within {ToolInstallTimeout}.");
            Assert.True(install.Exit == 0, $"dotnet tool install Fieri.Mcp exited {install.Exit}.\nstdout:\n{install.Out}\nstderr:\n{install.Err}");

            var policy = Path.Combine(RepoRoot(), "examples", "echo-policy.json");
            var run = await RunAsync(InstalledCommand(toolPath, "fieri-mcp"), ["--policy", policy], RepoRoot(), ToolRunTimeout);
            Assert.False(run.TimedOut, $"fieri-mcp did not exit within {ToolRunTimeout} after stdin was closed.");
            Assert.True(run.Exit == 0, $"fieri-mcp exited {run.Exit}.\nstdout:\n{run.Out}\nstderr:\n{run.Err}");
            Assert.DoesNotContain("Unhandled exception", run.Err, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TryDelete(toolPath);
        }
    }

    // AC5: a file under docs/ explains installing from the local folder.
    [Fact]
    public void DocsExplainLocalFolderInstall()
    {
        var docs = Path.Combine(RepoRoot(), "docs");
        var explained = Directory.EnumerateFiles(docs, "*", SearchOption.AllDirectories)
            .Where(file => file.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            .Select(File.ReadAllText)
            .Any(text => text.Contains("dotnet tool install", StringComparison.Ordinal)
                      && text.Contains("--add-source", StringComparison.Ordinal)
                      && text.Contains("--tool-path", StringComparison.Ordinal));

        Assert.True(explained,
            "No file under docs/ explains `dotnet tool install ... --add-source <artifacts> --tool-path <dir>`.");
    }

    // AC6: packaging is local only; the script contains no push command or nuget.org push URL.
    [Fact]
    public void PackScriptNeverPublishes()
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot(), "scripts", "pack.sh"));
        Assert.Contains("dotnet pack", text, StringComparison.Ordinal);
        Assert.DoesNotContain("nuget push", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("nuget.org", text, StringComparison.OrdinalIgnoreCase);
    }

    static string InstalledCommand(string toolPath, string command) =>
        Path.Combine(toolPath, OperatingSystem.IsWindows() ? command + ".exe" : command);

    static string NewTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "fieri-tool-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    static void TryDelete(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    sealed record ProcessResult(int Exit, string Out, string Err, bool TimedOut);

    static async Task<ProcessResult> RunAsync(string fileName, string[] args, string workingDirectory, TimeSpan timeout)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args) startInfo.ArgumentList.Add(arg);
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_NOLOGO"] = "1";
        startInfo.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";

        using var process = new Process { StartInfo = startInfo };
        Assert.True(process.Start(), $"Could not start '{fileName}'.");

        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();

        // For fieri-mcp, closing stdin is the event under test: the server reads EOF and exits.
        process.StandardInput.Close();

        var timedOut = false;
        using (var cts = new CancellationTokenSource(timeout))
        {
            try
            {
                await process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                timedOut = true;
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync();
            }
        }

        return new ProcessResult(process.ExitCode, await stdout, await stderr, timedOut);
    }
}
