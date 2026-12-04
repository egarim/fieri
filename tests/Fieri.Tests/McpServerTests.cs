using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Xunit;

// T-FIE-15: integration tests for `fieri mcp`. Each test starts a real server process
// (dotnet src/Fieri.Mcp/bin/<configuration>/net10.0/Fieri.Mcp.dll --policy <file>) and drives it
// over stdin/stdout with newline-delimited JSON-RPC 2.0, exactly as an MCP client would.
public sealed class McpServerTests
{
    static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Fieri.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    static string ServerDll()
    {
        // The build that produced the current test run is the most recent one, whichever
        // configuration the solution chose for this project reference.
        var bin = Path.Combine(RepoRoot(), "src", "Fieri.Mcp", "bin");
        var found = Directory.Exists(bin)
            ? Directory.GetFiles(bin, "Fieri.Mcp.dll", SearchOption.AllDirectories)
                .Where(path => Path.GetFileName(Path.GetDirectoryName(path)) == "net10.0")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault()
            : null;
        return found ?? throw new InvalidOperationException("src/Fieri.Mcp has not been built.");
    }

    static string DotnetHost()
    {
        var current = Environment.ProcessPath;
        if (current is not null && Path.GetFileNameWithoutExtension(current).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            return current;
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        return !string.IsNullOrEmpty(host) && File.Exists(host) ? host : "dotnet";
    }

    /// <summary>A live server process, its stdin writer, and its captured stderr.</summary>
    sealed class ServerProcess : IDisposable
    {
        readonly Process process = new();
        readonly StringBuilder stderr = new();

        public ServerProcess(string policyRelative)
        {
            var root = RepoRoot();
            var start = new ProcessStartInfo(DotnetHost())
            {
                WorkingDirectory = root,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            start.ArgumentList.Add(ServerDll());
            start.ArgumentList.Add("--policy");
            start.ArgumentList.Add(Path.Combine(root, policyRelative));
            start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            start.Environment["DOTNET_NOLOGO"] = "1";
            process.StartInfo = start;
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (stderr) stderr.AppendLine(e.Data); };
            process.Start();
            process.BeginErrorReadLine();
        }

        public string Stderr
        {
            get { lock (stderr) return stderr.ToString(); }
        }

        public async Task SendAsync(string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json + "\n");
            await process.StandardInput.BaseStream.WriteAsync(bytes);
            await process.StandardInput.BaseStream.FlushAsync();
        }

        public async Task SendRawAsync(byte[] bytes)
        {
            await process.StandardInput.BaseStream.WriteAsync(bytes);
            await process.StandardInput.BaseStream.WriteAsync(new[] { (byte)'\n' });
            await process.StandardInput.BaseStream.FlushAsync();
        }

        public async Task<JsonElement> ReadAsync()
        {
            var read = process.StandardOutput.ReadLineAsync();
            var finished = await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(30)));
            if (finished != read) throw new TimeoutException($"The MCP server did not answer. stderr:\n{Stderr}");
            var line = await read;
            if (line is null) throw new InvalidOperationException($"The MCP server closed stdout. stderr:\n{Stderr}");
            using var document = JsonDocument.Parse(line);
            return document.RootElement.Clone();
        }

        public async Task InitializeAsync()
        {
            await SendAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"fieri-tests","version":"1.0.0"}}}""");
            var response = await ReadAsync();
            Assert.Equal("2.0", response.GetProperty("jsonrpc").GetString());
            Assert.True(response.TryGetProperty("result", out _), response.ToString());
            // Notifications are not answered; nothing is read after this.
            await SendAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        }

        public async Task<JsonElement> CallToolAsync(int id, string name, string argumentsJson)
        {
            await SendAsync("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"method\":\"tools/call\",\"params\":{\"name\":\"" + name + "\",\"arguments\":" + argumentsJson + "}}");
            return await ReadAsync();
        }

        public static string TextOf(JsonElement response)
        {
            Assert.True(response.TryGetProperty("result", out var result), response.ToString());
            Assert.False(result.GetProperty("isError").GetBoolean(), result.ToString());
            return result.GetProperty("content")[0].GetProperty("text").GetString()!;
        }

        public void Dispose()
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                }
            }
            catch (InvalidOperationException) { }
            process.Dispose();
        }
    }

    // AC1: after initialize, tools/list returns exactly the three tools, each with an inputSchema.
    [Fact]
    public async Task ToolsList_ReturnsExactlyAnalyzeValidatePlanAndRunPlan()
    {
        using var server = new ServerProcess("examples/echo-policy.json");
        await server.InitializeAsync();
        await server.SendAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        var response = await server.ReadAsync();

        var tools = response.GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
        Assert.Equal(3, tools.Length);
        Assert.Equal(
            new HashSet<string> { "analyze", "validate_plan", "run_plan" },
            tools.Select(tool => tool.GetProperty("name").GetString()!).ToHashSet());
        Assert.All(tools, tool => Assert.Equal(JsonValueKind.Object, tool.GetProperty("inputSchema").ValueKind));
    }

    // AC2: an allowed echo plan returns the published evidence shape, completed with one passed step.
    [Fact]
    public async Task RunPlan_AllowedEcho_ReturnsCompletedPublishedEvidence()
    {
        using var server = new ServerProcess("examples/echo-policy.json");
        await server.InitializeAsync();
        var response = await server.CallToolAsync(2, "run_plan",
            """{"steps":[{"id":"one","capability":"echo","arguments":{"message":"hello"}}]}""");

        using var document = JsonDocument.Parse(ServerProcess.TextOf(response));
        var evidence = document.RootElement;
        Assert.Equal("1.0", evidence.GetProperty("schemaVersion").GetString());
        Assert.Equal("Completed", evidence.GetProperty("status").GetString());
        Assert.True(evidence.GetProperty("succeeded").GetBoolean());
        var steps = evidence.GetProperty("steps").EnumerateArray().ToArray();
        Assert.Single(steps);
        Assert.Equal("one", steps[0].GetProperty("name").GetString());
        Assert.Equal("passed", steps[0].GetProperty("result").GetString());
    }

    // AC3: the startup policy denies file.write; an inline policy in the arguments cannot widen it,
    // and the server keeps using the startup policy afterwards.
    [Fact]
    public async Task RunPlan_DeniedFileWrite_IsRefused_AndArgumentsCannotWidenThePolicy()
    {
        using var server = new ServerProcess("examples/echo-policy.json");
        await server.InitializeAsync();

        const string write = """{"steps":[{"id":"write","capability":"file.write","arguments":{"path":"out.txt","text":"hello"}}]}""";
        AssertRefused(await server.CallToolAsync(2, "run_plan", write));

        // A policy field that tries to allow file.write is ignored; the startup policy still denies it.
        const string widened = """{"policy":{"allowedCapabilities":["echo","file.write"],"writeRoots":["."],"network":true},"steps":[{"id":"write","capability":"file.write","arguments":{"path":"out.txt","text":"hello"}}]}""";
        AssertRefused(await server.CallToolAsync(3, "run_plan", widened));

        // The same server still runs a plan the startup policy allows.
        var allowed = await server.CallToolAsync(4, "run_plan",
            """{"steps":[{"id":"one","capability":"echo","arguments":{"message":"hello"}}]}""");
        using var document = JsonDocument.Parse(ServerProcess.TextOf(allowed));
        Assert.Equal("Completed", document.RootElement.GetProperty("status").GetString());
        Assert.True(document.RootElement.GetProperty("succeeded").GetBoolean());
    }

    static void AssertRefused(JsonElement response)
    {
        using var document = JsonDocument.Parse(ServerProcess.TextOf(response));
        var evidence = document.RootElement;
        Assert.False(evidence.GetProperty("succeeded").GetBoolean());
        Assert.Equal("Refused", evidence.GetProperty("status").GetString());
        foreach (var step in evidence.GetProperty("steps").EnumerateArray())
            Assert.NotEqual("passed", step.GetProperty("result").GetString());
    }

    // AC4: an invalid byte sequence yields a -32700 parse error and the connection stays usable.
    [Fact]
    public async Task InvalidJsonBytes_ReturnParseError_AndTheConnectionKeepsWorking()
    {
        using var server = new ServerProcess("examples/echo-policy.json");
        await server.InitializeAsync();

        await server.SendRawAsync([0xFF, 0xFE, (byte)'{', (byte)'x']);
        var error = await server.ReadAsync();
        Assert.Equal(-32700, error.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(JsonValueKind.Null, error.GetProperty("id").ValueKind);

        await server.SendAsync("""{"jsonrpc":"2.0","id":9,"method":"tools/list"}""");
        var response = await server.ReadAsync();
        Assert.Equal(3, response.GetProperty("result").GetProperty("tools").GetArrayLength());
    }

    // AC5: analyze returns a structured Roslyn diagnostic and does not crash the server.
    [Fact]
    public async Task Analyze_InvalidScript_ReturnsStructuredDiagnostic_AndServerSurvives()
    {
        using var server = new ServerProcess("examples/echo-policy.json");
        await server.InitializeAsync();

        var response = await server.CallToolAsync(2, "analyze", """{"script":"int x = \"oops\";"}""");
        using var document = JsonDocument.Parse(ServerProcess.TextOf(response));
        var diagnostics = document.RootElement.GetProperty("diagnostics").EnumerateArray().ToArray();
        Assert.NotEmpty(diagnostics);
        Assert.Contains(diagnostics, diagnostic => diagnostic.GetProperty("code").GetString() == "CS0029");
        foreach (var diagnostic in diagnostics)
        {
            Assert.False(string.IsNullOrEmpty(diagnostic.GetProperty("severity").GetString()));
            Assert.False(string.IsNullOrEmpty(diagnostic.GetProperty("code").GetString()));
            Assert.False(string.IsNullOrEmpty(diagnostic.GetProperty("message").GetString()));
        }

        // The server still answers after a compiler error was reported.
        await server.SendAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/list"}""");
        var after = await server.ReadAsync();
        Assert.Equal(3, after.GetProperty("result").GetProperty("tools").GetArrayLength());
    }

    // AC6: validate_plan on an object without a steps array is invalid and names steps.
    [Fact]
    public async Task ValidatePlan_MissingSteps_ReturnsInvalidAndMentionsSteps()
    {
        using var server = new ServerProcess("examples/echo-policy.json");
        await server.InitializeAsync();

        var response = await server.CallToolAsync(2, "validate_plan", """{"id":"no-steps"}""");
        using var document = JsonDocument.Parse(ServerProcess.TextOf(response));
        Assert.False(document.RootElement.GetProperty("valid").GetBoolean());
        Assert.Contains("steps", document.RootElement.GetProperty("message").GetString()!, StringComparison.OrdinalIgnoreCase);
    }

    // AC7: README documents how to start the server and the three tools; status records the work.
    [Fact]
    public void Documentation_DescribesTheMcpServerAndItsTools()
    {
        var readme = File.ReadAllText(Path.Combine(RepoRoot(), "README.md"));
        Assert.Contains("fieri mcp --policy", readme);
        foreach (var tool in new[] { "analyze", "validate_plan", "run_plan" })
            Assert.Contains(tool, readme);

        var status = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "IMPLEMENTATION-STATUS.md"));
        Assert.Contains("MCP", status);
        Assert.Contains("McpServerTests", status);
    }
}
