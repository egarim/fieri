using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fieri.Core;
using Xunit;

// T-FIE-47: the read-only MCP skill tools. Each server test starts a real server process
// (dotnet src/Fieri.Mcp/bin/<configuration>/net10.0/Fieri.Mcp.dll --policy <file> --skill-store <file>
// [--reviewers <file>]) on a temporary store holding a skill labelled "demo", and drives it over stdin/stdout.
public sealed class McpSkillToolsTests : IDisposable
{
    const string DemoPlan = """
        {"name":"demo","title":"Demo echo skill","version":"1.2.0","steps":[{"id":"s1","capability":"echo","arguments":{"message":"hi"}}]}
        """;

    readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("fieri-mcp-skills-");
    readonly string storePath;
    readonly string demoFingerprint;

    public McpSkillToolsTests()
    {
        storePath = Path.Combine(dir.FullName, "skills.jsonl");
        demoFingerprint = new FileSkillStore(storePath).Add(DemoPlan).Fingerprint;
    }

    public void Dispose()
    {
        try { dir.Delete(recursive: true); }
        catch (IOException) { }
    }

    static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "Fieri.slnx"))) return d.FullName;
        throw new InvalidOperationException("Fieri.slnx not found above the test output directory.");
    }

    static string ServerDll()
    {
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

        public ServerProcess(params string[] extraArguments)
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
            start.ArgumentList.Add(Path.Combine(root, "examples", "echo-policy.json"));
            foreach (var argument in extraArguments) start.ArgumentList.Add(argument);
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

        public bool HasExited => process.HasExited;

        public async Task SendAsync(string json)
        {
            await process.StandardInput.BaseStream.WriteAsync(Encoding.UTF8.GetBytes(json + "\n"));
            await process.StandardInput.BaseStream.FlushAsync();
        }

        public async Task<JsonElement> ReadAsync()
        {
            var read = process.StandardOutput.ReadLineAsync();
            var finished = await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(30)));
            if (finished != read) throw new TimeoutException($"The MCP server did not answer. stderr:\n{Stderr}");
            var line = await read ?? throw new InvalidOperationException($"The MCP server closed stdout. stderr:\n{Stderr}");
            using var document = JsonDocument.Parse(line);
            return document.RootElement.Clone();
        }

        public async Task InitializeAsync()
        {
            await SendAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"fieri-tests","version":"1.0.0"}}}""");
            var response = await ReadAsync();
            Assert.True(response.TryGetProperty("result", out _), response.ToString());
            await SendAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        }

        public async Task<JsonElement> CallToolAsync(int id, string name, string argumentsJson)
        {
            await SendAsync("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"method\":\"tools/call\",\"params\":{\"name\":\"" + name + "\",\"arguments\":" + argumentsJson + "}}");
            return await ReadAsync();
        }

        public async Task<string[]> ToolNamesAsync(int id)
        {
            await SendAsync("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"method\":\"tools/list\"}");
            var response = await ReadAsync();
            return [.. response.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()!)];
        }

        // The tool's JSON text; the call must not be an error.
        public static JsonElement ResultOf(JsonElement response)
        {
            Assert.True(response.TryGetProperty("result", out var result), response.ToString());
            Assert.False(result.GetProperty("isError").GetBoolean(), result.ToString());
            using var document = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
            return document.RootElement.Clone();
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

    // AC1: list_skills returns the store's skill "demo", with no error.
    [Fact]
    public async Task ListSkills_ReturnsSkillsFromStore()
    {
        using var server = new ServerProcess("--skill-store", storePath);
        await server.InitializeAsync();

        var listing = ServerProcess.ResultOf(await server.CallToolAsync(2, "list_skills", "{}"));

        Assert.Equal(Path.GetFullPath(storePath), listing.GetProperty("store").GetString());
        var skill = Assert.Single(listing.GetProperty("skills").EnumerateArray());
        Assert.Equal("demo", skill.GetProperty("name").GetString());
        Assert.Equal(demoFingerprint, skill.GetProperty("fingerprint").GetString());
        Assert.Equal("pending", skill.GetProperty("status").GetString());
    }

    // AC2: check_skill "demo" returns its title and version.
    [Fact]
    public async Task CheckSkill_KnownName_ReturnsDetails()
    {
        using var server = new ServerProcess("--skill-store", storePath);
        await server.InitializeAsync();

        var check = ServerProcess.ResultOf(await server.CallToolAsync(2, "check_skill", """{"name":"demo"}"""));

        Assert.True(check.GetProperty("found").GetBoolean());
        var skill = check.GetProperty("skill");
        Assert.Equal("demo", skill.GetProperty("name").GetString());
        Assert.Equal("Demo echo skill", skill.GetProperty("title").GetString());
        Assert.Equal("1.2.0", skill.GetProperty("version").GetString());
        Assert.Equal(demoFingerprint, skill.GetProperty("fingerprint").GetString());
        // A pending skill is not replayable; the reason is the store's ReplayRefusal.
        Assert.False(skill.GetProperty("replayable").GetBoolean());
        Assert.Contains("not approved", skill.GetProperty("replayRefusal").GetString());

        // The fingerprint names the same skill.
        var byFingerprint = ServerProcess.ResultOf(await server.CallToolAsync(3, "check_skill", "{\"name\":\"" + demoFingerprint + "\"}"));
        Assert.Equal("demo", byFingerprint.GetProperty("skill").GetProperty("name").GetString());
    }

    // AC3: check_skill "missing" reports the skill is absent; the server answers and keeps serving.
    [Fact]
    public async Task CheckSkill_UnknownName_ReturnsNotFound()
    {
        using var server = new ServerProcess("--skill-store", storePath);
        await server.InitializeAsync();

        var check = ServerProcess.ResultOf(await server.CallToolAsync(2, "check_skill", """{"name":"missing"}"""));

        Assert.False(check.GetProperty("found").GetBoolean());
        Assert.Equal("missing", check.GetProperty("name").GetString());
        Assert.Contains("No skill named 'missing'", check.GetProperty("message").GetString());
        Assert.False(check.TryGetProperty("skill", out _));

        // Still serving after the miss.
        var listing = ServerProcess.ResultOf(await server.CallToolAsync(3, "list_skills", "{}"));
        Assert.Single(listing.GetProperty("skills").EnumerateArray());
        Assert.False(server.HasExited, server.Stderr);
    }

    // AC4: the tool list adds list_skills and check_skill and no tool that changes or runs a skill.
    [Fact]
    public async Task NewTools_AreReadOnly()
    {
        var before = File.ReadAllBytes(storePath);
        using var server = new ServerProcess("--skill-store", storePath);
        await server.InitializeAsync();

        var names = await server.ToolNamesAsync(2);

        Assert.Contains("list_skills", names);
        Assert.Contains("check_skill", names);
        foreach (var forbidden in new[] { "add_skill", "approve_skill", "revoke_skill", "run_skill" })
        {
            Assert.DoesNotContain(forbidden, names);
            var call = await server.CallToolAsync(3, forbidden, """{"name":"demo"}""");
            Assert.True(call.GetProperty("result").GetProperty("isError").GetBoolean(), call.ToString());
        }
        Assert.Equal(["analyze", "validate_plan", "run_plan", "list_skills", "check_skill"], names);

        // Reading the store through both tools leaves its bytes unchanged.
        ServerProcess.ResultOf(await server.CallToolAsync(4, "list_skills", "{}"));
        ServerProcess.ResultOf(await server.CallToolAsync(5, "check_skill", """{"name":"demo"}"""));
        Assert.Equal(before, File.ReadAllBytes(storePath));
    }

    // AC5: SkillStore.ReplayRefusal is a public property with a getter that does not throw and no setter.
    [Fact]
    public void SkillStore_ReplayRefusal_IsPublicReadOnly()
    {
        var property = typeof(SkillStore).GetProperty("ReplayRefusal", BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(property);
        Assert.True(property!.CanRead);
        Assert.NotNull(property.GetGetMethod());
        Assert.False(property.CanWrite);
        Assert.Null(property.GetSetMethod(nonPublic: true));

        var store = new FileSkillStore(storePath);
        Assert.Null(property.GetValue(store));

        // It reports the reason of the latest replay check.
        var policy = RunPolicy.Parse("""{"allowedCapabilities":["echo"],"writeRoots":["."],"network":false}""", dir.FullName);
        Assert.False(store.CanReplay(demoFingerprint, policy));
        Assert.Contains("not approved", store.ReplayRefusal);
        Assert.False(store.CanReplay(new string('0', 64), policy));
        Assert.Equal("the fingerprint is not in the store.", store.ReplayRefusal);
    }

    // AC6: --reviewers is accepted with --skill-store; the server starts and list_skills works.
    [Fact]
    public async Task CheckSkill_WithReviewers_AcceptsOptionalReviewers()
    {
        var reviewersPath = Path.Combine(dir.FullName, "reviewers.json");
        File.WriteAllText(reviewersPath, new JsonObject
        {
            ["keys"] = new JsonArray
            {
                new JsonObject { ["keyId"] = "build-1", ["publicKey"] = NewPublicKey(), ["owner"] = "Ana" },
                new JsonObject { ["keyId"] = "review-1", ["publicKey"] = NewPublicKey(), ["owner"] = "Bea", ["roles"] = new JsonArray("reviewer") },
            },
        }.ToJsonString());

        using var server = new ServerProcess("--skill-store", storePath, "--reviewers", reviewersPath);
        await server.InitializeAsync();

        var listing = ServerProcess.ResultOf(await server.CallToolAsync(2, "list_skills", "{}"));

        Assert.True(listing.GetProperty("reviewers").GetBoolean());
        var skill = Assert.Single(listing.GetProperty("skills").EnumerateArray());
        Assert.Equal("demo", skill.GetProperty("name").GetString());
        Assert.False(skill.GetProperty("reusable").GetBoolean());
        var check = ServerProcess.ResultOf(await server.CallToolAsync(3, "check_skill", """{"name":"demo"}"""));
        Assert.True(check.GetProperty("found").GetBoolean());
        Assert.DoesNotContain("fieri:", server.Stderr);
        Assert.False(server.HasExited, server.Stderr);
    }

    // A malformed --reviewers file, or --reviewers without --skill-store, stops the server before it serves anything.
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task Reviewers_RefusedAtStartup(bool withStore, int exitCode)
    {
        var reviewersPath = Path.Combine(dir.FullName, "bad-reviewers.json");
        File.WriteAllText(reviewersPath, """{"keys":[]}""");
        var arguments = withStore ? new[] { "--skill-store", storePath, "--reviewers", reviewersPath } : ["--reviewers", reviewersPath];
        var start = new ProcessStartInfo(DotnetHost()) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        start.ArgumentList.Add(ServerDll());
        start.ArgumentList.Add("--policy");
        start.ArgumentList.Add(Path.Combine(RepoRoot(), "examples", "echo-policy.json"));
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(30000));
        Assert.Equal(exitCode, process.ExitCode);
        Assert.Equal("", await stdout);
        Assert.Contains(withStore ? "--reviewers" : "Usage:", stderr);
    }

    static string NewPublicKey() => Convert.ToBase64String(Ed25519.PublicKeyFromSeed(RandomNumberGenerator.GetBytes(32)));
}
